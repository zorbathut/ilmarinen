using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>
/// What each worker's last Docker sweep could prove neither dead nor alive, for the worker page, and the operator's deletions of it. Held in memory only, like workspace usage: a worker resends its report on every resume. See CLAUDE.md "Docker cleanup".
/// </summary>
public class DockerLeftoversService
{
    /// <summary>The first protocol version whose workers report leftovers and take deletions.</summary>
    public const int FromProtocolVersion = 3;

    /// <summary>How old a leftover must be for "delete all" to take it: a run still going would be younger.</summary>
    public static readonly TimeSpan BulkMinimumAge = TimeSpan.FromDays(1);

    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, DockerLeftoversReport> _reports = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DockerLeftoverDeleteResult>> _pending = new();
    private readonly WorkerSessions _sessions;
    private readonly WorkerMessenger _messenger;
    private readonly ILogger<DockerLeftoversService> _logger;

    public DockerLeftoversService(WorkerSessions sessions, WorkerMessenger messenger, ILogger<DockerLeftoversService> logger)
    {
        _sessions = sessions;
        _messenger = messenger;
        _logger = logger;
    }

    public void SetReport(Guid workerId, DockerLeftoversReport report)
    {
        _reports[workerId] = report;
    }

    public void Forget(Guid workerId)
    {
        _reports.TryRemove(workerId, out _);
    }

    /// <summary>
    /// The worker's leftovers as the page shows them, without those the server can tell are alive though the worker can't: whatever another connected worker made, and whatever was made in the PID namespace of a connected worker on the same daemon, which judges that namespace's owners itself (alive, it keeps them; dead, its next sweep removes them). Null when the worker hasn't reported.
    /// </summary>
    public DockerLeftoversView? ViewFor(Guid workerId)
    {
        if (!_reports.TryGetValue(workerId, out var report))
        {
            return null;
        }

        var connected = ConnectedReports();
        var liveOwners = connected.Where(r => r.Report.Reporter != null).Select(r => r.Report.Reporter!).ToHashSet();
        var judgedNamespaces = connected.Where(r => r.Report.DaemonId == report.DaemonId && r.Report.Reporter != null).Select(r => r.Report.Reporter!.PidNamespace).ToHashSet();
        var shown = report.Leftovers.Where(l => l.Owner == null || (!liveOwners.Contains(l.Owner) && !judgedNamespaces.Contains(l.Owner.PidNamespace))).ToList();
        var sameDaemon = connected.Where(r => r.WorkerId != workerId && r.Report.DaemonId == report.DaemonId).Select(r => r.WorkerId).Order().ToList();
        return new DockerLeftoversView(report.SweptAt, shown, report.TotalCount - (report.Leftovers.Count - shown.Count), sameDaemon);
    }

    /// <summary>Whether the worker's connection can take deletions, or null when it isn't connected.</summary>
    public bool? Supported(Guid workerId)
    {
        return _sessions.ByWorker(workerId) is { } session ? session.ProtocolVersion >= FromProtocolVersion : null;
    }

    /// <summary>
    /// Asks the worker to delete one leftover and waits for its answer. Only a leftover the page shows can be asked for: anything else is NotALeftover without asking, so this never becomes a way to delete arbitrary Docker objects on a worker's host.
    /// </summary>
    public async Task<DockerLeftoverDeleteResult> RequestDeleteAsync(Guid workerId, DockerLeftoverRef leftover)
    {
        if (ViewFor(workerId) is not { } view || !view.Leftovers.Any(l => l.Kind == leftover.Kind && l.Id == leftover.Id))
        {
            return new DockerLeftoverDeleteResult { Status = DockerLeftoverDeleteStatus.NotALeftover, Error = "Not among the worker's reported leftovers; reload the page." };
        }
        if (_sessions.ByWorker(workerId) is not { Resumed: true } session)
        {
            return new DockerLeftoverDeleteResult { Status = DockerLeftoverDeleteStatus.Failed, Error = "Worker not connected." };
        }
        if (session.ProtocolVersion < FromProtocolVersion)
        {
            return new DockerLeftoverDeleteResult { Status = DockerLeftoverDeleteStatus.Failed, Error = "The worker is too old to delete Docker leftovers." };
        }

        var key = Key(session.ConnectionId, leftover);
        var tcs = new TaskCompletionSource<DockerLeftoverDeleteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        try
        {
            _messenger.Send(session.ConnectionId, $"deletion of Docker leftover {leftover.Kind} {leftover.Id}", client => client.DeleteDockerLeftover(leftover));
            using var timeout = new CancellationTokenSource(AnswerTimeout);
            return await tcs.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return new DockerLeftoverDeleteResult { Status = DockerLeftoverDeleteStatus.Timeout, Error = "The worker is still deleting it; its next report will show whether it went." };
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    public void Complete(string connectionId, DockerLeftoverRef leftover, DockerLeftoverDeleteResult result)
    {
        if (_pending.TryRemove(Key(connectionId, leftover), out var tcs))
        {
            tcs.TrySetResult(result);
        }
        // Otherwise the request timed out first, which its answer already said could happen; the report that follows the deletion shows the outcome.
    }

    /// <summary>
    /// Asks the worker to delete every leftover older than <see cref="BulkMinimumAge"/>, sparing what other connected workers made. Returns false when the worker can't take it. The worker answers with a fresh report, not per item.
    /// </summary>
    public bool RequestDeleteAll(Guid workerId)
    {
        if (_sessions.ByWorker(workerId) is not { Resumed: true } session || session.ProtocolVersion < FromProtocolVersion)
        {
            return false;
        }

        var request = new DockerLeftoversBulkDelete
        {
            CreatedBefore = DateTimeOffset.UtcNow - BulkMinimumAge,
            SparedOwners = ConnectedReports().Where(r => r.WorkerId != workerId && r.Report.Reporter != null).Select(r => r.Report.Reporter!).ToList()
        };
        _logger.LogInformation("Asking worker {WorkerId} to delete its Docker leftovers made before {CreatedBefore}", workerId, request.CreatedBefore);
        _messenger.Send(session.ConnectionId, "deletion of Docker leftovers", client => client.DeleteDockerLeftovers(request));
        return true;
    }

    private List<(Guid WorkerId, DockerLeftoversReport Report)> ConnectedReports()
    {
        var connected = new List<(Guid, DockerLeftoversReport)>();
        foreach (var workerId in _sessions.All().Select(s => s.WorkerId).Distinct())
        {
            if (_reports.TryGetValue(workerId, out var report))
            {
                connected.Add((workerId, report));
            }
        }
        return connected;
    }

    private static string Key(string connectionId, DockerLeftoverRef leftover)
    {
        return $"{connectionId}:{leftover.Kind}:{leftover.Id}";
    }
}

/// <summary>A worker's leftovers as its page shows them. <see cref="TotalCount"/> counts those beyond the report's cap too; <see cref="SameDaemonWorkers"/> are other connected workers sweeping the same Docker daemon, whose pages list the same leftovers.</summary>
public sealed record DockerLeftoversView(DateTimeOffset SweptAt, IReadOnlyList<DockerLeftover> Leftovers, int TotalCount, IReadOnlyList<Guid> SameDaemonWorkers);
