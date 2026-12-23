using Ilmarinen.Models;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>Deletes of workspaces and git mirrors that someone asked for.</summary>
public class WorkspaceDeletionService
{
    /// <summary>A request awaiting its worker's answer. A mirror's id could also be a workspace's name, so it says which.</summary>
    private sealed record PendingKey(string ConnectionId, bool Mirror, string Name);

    /// <summary>How long a request waits for the worker's answer.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<PendingKey, TaskCompletionSource<DeleteWorkspaceResult>> _pending = new();
    private readonly WorkerRepository _workers;
    private readonly WorkerMessenger _messenger;
    private readonly WorkerSessions _sessions;
    private readonly ILogger<WorkspaceDeletionService> _logger;

    public WorkspaceDeletionService(WorkerRepository workers, WorkerMessenger messenger, WorkerSessions sessions, ILogger<WorkspaceDeletionService> logger)
    {
        _workers = workers;
        _messenger = messenger;
        _sessions = sessions;
        _logger = logger;
    }

    /// <summary>
    /// Asks a worker to delete one of its workspaces and waits for its answer. A name that isn't a workspace's is an Error, and a worker that isn't connected is NotFound, both without asking it. InUse means the running job has it, and the delete is queued until the job lets it go (<see cref="SendFreed"/>).
    /// </summary>
    public async Task<DeleteWorkspaceResult> RequestAsync(Guid workerId, string name)
    {
        if (!WorkspaceConfig.IsValidName(name, out var validationError))
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Error, Error = validationError };
        }

        var connectionId = _workers.FindConnectionIdByWorkerId(workerId);
        if (connectionId == null)
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.NotFound, Error = "Worker not found or not connected." };
        }

        var key = CreatePending(new PendingKey(connectionId, Mirror: false, name));
        _messenger.Send(connectionId, $"deletion of workspace {name}", client => client.DeleteWorkspace(name));
        var result = await WaitForResultAsync(key, AnswerTimeout);
        if (result.Status == DeleteWorkspaceStatus.InUse)
        {
            using (await _sessions.LockAsync(workerId))
            {
                _workers.QueueDelete(workerId, name);
                SendFreed(workerId);
            }
        }
        return result;
    }

    /// <summary>
    /// Asks a worker to delete one of the git mirrors it listed and waits for its answer. Any other id, or a worker that isn't connected, is NotFound without asking; a worker that hasn't listed its mirrors is an Error. InUse means a job is fetching into the mirror or checking out from it. That ends once its checkout is ready, long before its hold on its workspace, so the delete isn't queued: ask again.
    /// </summary>
    public async Task<DeleteWorkspaceResult> RequestMirrorAsync(Guid workerId, string mirrorId)
    {
        if (_sessions.ByWorker(workerId) is not { } session)
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.NotFound, Error = "Worker not found or not connected." };
        }
        if (session.Mirrors is not { } mirrors)
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Error, Error = "The worker hasn't listed its git mirrors: either it is too old to and needs updating, or listing them failed, which its log says." };
        }
        if (!mirrors.Any(m => m.Id == mirrorId))
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.NotFound, Error = "The worker has no such git mirror." };
        }

        var key = CreatePending(new PendingKey(session.ConnectionId, Mirror: true, mirrorId));
        _messenger.Send(session.ConnectionId, $"deletion of git mirror {mirrorId}", client => client.DeleteMirror(mirrorId));
        var result = await WaitForResultAsync(key, AnswerTimeout);
        return result.Status == DeleteWorkspaceStatus.InUse ? result with { Error = "A job is fetching or checking out from this git mirror; try again once its pipeline has started." } : result;
    }

    /// <summary>
    /// Sends the queued deletes, not yet sent, of every workspace the worker's latest state no longer has its job holding. Called under the worker's session lock with each new state, before any dispatch, so a delete reaches the worker ahead of the next assignment, which could take the workspace again. A refusal can arrive after the state that frees the workspace, so queueing calls it too.
    /// </summary>
    public void SendFreed(Guid workerId)
    {
        if (_sessions.ByWorker(workerId) is not { Resumed: true, State: { } state } session)
        {
            return;
        }
        foreach (var name in _workers.TakeQueuedDeletesToSend(workerId, state.Workspace))
        {
            _logger.LogInformation("Worker {WorkerId}'s state no longer has its job holding workspace {WorkspaceName}; sending the delete asked for while it did", workerId, name);
            _messenger.Send(session.ConnectionId, $"queued deletion of workspace {name}", client => client.DeleteWorkspace(name));
        }
    }

    /// <summary>
    /// Settles a queued delete by the worker's answer, whichever request it answers. Refused again, the job has the workspace once more, and it waits again; gone, it is done; failed, it is reported and dropped. Caller holds the worker's session lock.
    /// </summary>
    public void Answered(Guid workerId, string name, DeleteWorkspaceResult result)
    {
        if (!_workers.IsDeleteQueued(workerId, name))
        {
            return;
        }
        switch (result.Status)
        {
            case DeleteWorkspaceStatus.InUse:
                _workers.QueueDelete(workerId, name);
                SendFreed(workerId);
                break;
            case DeleteWorkspaceStatus.Success:
            case DeleteWorkspaceStatus.NotFound:
                _workers.UnqueueDelete(workerId, name);
                break;
            default:
                _logger.LogWarning("Worker {WorkerId} failed to delete workspace {WorkspaceName}, which was queued for when its job ended: {Status} {Error}", workerId, name, result.Status, result.Error);
                _workers.UnqueueDelete(workerId, name);
                break;
        }
    }

    private PendingKey CreatePending(PendingKey key)
    {
        var tcs = new TaskCompletionSource<DeleteWorkspaceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        return key;
    }

    private async Task<DeleteWorkspaceResult> WaitForResultAsync(PendingKey key, TimeSpan timeout)
    {
        if (!_pending.TryGetValue(key, out var tcs))
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Error, Error = "No pending deletion." };

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var result = await tcs.Task.WaitAsync(cts.Token);
            return result;
        }
        catch (OperationCanceledException)
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Timeout, Error = "Worker did not respond in time." };
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    public void Complete(string connectionId, string name, DeleteWorkspaceResult result)
    {
        Complete(new PendingKey(connectionId, Mirror: false, name), result);
    }

    public void CompleteMirror(string connectionId, string mirrorId, DeleteWorkspaceResult result)
    {
        Complete(new PendingKey(connectionId, Mirror: true, mirrorId), result);
    }

    private void Complete(PendingKey key, DeleteWorkspaceResult result)
    {
        if (_pending.TryRemove(key, out var tcs))
        {
            tcs.TrySetResult(result);
        }
    }
}
