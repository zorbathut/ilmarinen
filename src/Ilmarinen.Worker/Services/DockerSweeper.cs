using Ilmarinen.Docker;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Worker.Services;

/// <summary>
/// The worker's side of Docker cleanup: sweeps its daemon (reaping what dead owners left, and pruning dangling images), describes what it couldn't judge for the worker page, and deletes leftovers an operator picks. See CLAUDE.md "Docker cleanup".
/// </summary>
internal sealed class DockerSweeper
{
    public static readonly TimeSpan DanglingGrace = TimeSpan.FromHours(24);

    private readonly ResourceOwner? _owner;
    private readonly ILogger _logger;

    // Only the sweep loop touches it, one sweep at a time.
    private readonly DanglingImagePruner? _pruner;

    public DockerSweeper(ResourceOwner? owner, bool pruneDanglingImages, ILogger logger)
    {
        _owner = owner;
        _logger = logger;
        _pruner = pruneDanglingImages ? new DanglingImagePruner(DanglingGrace) : null;
    }

    /// <summary>Reaps, prunes dangling images if configured to, and returns the report for the worker page.</summary>
    public async Task<DockerLeftoversReport> SweepAsync(CancellationToken cancellationToken)
    {
        using var client = DockerClientFactory.Create();
        var reaper = new DockerReaper(client, _owner, message => _logger.LogWarning("Docker sweep: {Message}", message));
        var reaped = await reaper.ReapAsync(cancellationToken);
        if (reaped.ContainersRemoved + reaped.NetworksRemoved + reaped.ImagesRemoved > 0)
        {
            _logger.LogInformation("Docker sweep removed what dead owners left: {Containers} containers, {Networks} networks, {Images} images", reaped.ContainersRemoved, reaped.NetworksRemoved, reaped.ImagesRemoved);
        }

        if (_pruner != null)
        {
            var pruned = await _pruner.PruneAsync(client, DateTimeOffset.UtcNow, message => _logger.LogWarning("Docker sweep: {Message}", message), cancellationToken);
            if (pruned > 0)
            {
                _logger.LogInformation("Docker sweep pruned {Count} dangling images", pruned);
            }
        }

        foreach (var stuck in reaped.NetworksStuck)
        {
            // Usually another reaper emptying it at the same moment; one that turns up sweep after sweep is stuck.
            _logger.LogInformation("Docker sweep couldn't remove a dead run's network, and will try again: {Network}", stuck);
        }
        if (reaped.Leftovers.Count > 0)
        {
            _logger.LogInformation("Docker sweep found {Count} leftovers whose owner it can't judge; they're listed on the worker's page", reaped.Leftovers.Count);
        }

        var info = await client.System.GetSystemInfoAsync(cancellationToken);
        return new DockerLeftoversReport
        {
            DaemonId = info.ID,
            Reporter = _owner?.ToInfo(),
            SweptAt = DateTimeOffset.UtcNow,
            Leftovers = Fitting(reaped.Leftovers),
            TotalCount = reaped.Leftovers.Count
        };
    }

    /// <summary>
    /// The oldest leftovers that fit the report's budget, and at most <see cref="DockerLeftoversReport.MaxLeftovers"/> of them. Bounded by size, not only count: a report over SignalR's 32 KB limit closes the connection, and since the report is resent on every resume, the worker would never keep one. A name too long for a row's share is shortened, for display only; a row is deleted by its ID.
    /// </summary>
    internal static List<DockerLeftover> Fitting(IReadOnlyList<DockerLeftover> leftovers)
    {
        const int maxNameLength = 120;
        var fitting = new List<DockerLeftover>();
        var bytes = 0;
        foreach (var leftover in leftovers.Take(DockerLeftoversReport.MaxLeftovers))
        {
            var row = leftover.Name.Length > maxNameLength ? leftover with { Name = leftover.Name[..maxNameLength] + "…" } : leftover;
            bytes += JsonSerializer.SerializeToUtf8Bytes(row, JsonOptions).Length;
            if (bytes > DockerLeftoversReport.MaxRowBytes)
            {
                break;
            }
            fitting.Add(row);
        }
        return fitting;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<DockerLeftoverDeleteResult> DeleteAsync(DockerLeftoverRef leftover, CancellationToken cancellationToken)
    {
        using var client = DockerClientFactory.Create();
        var reaper = new DockerReaper(client, _owner, message => _logger.LogWarning("Deleting Docker leftover: {Message}", message));
        var result = await reaper.DeleteLeftoverAsync(leftover, cancellationToken);
        _logger.LogInformation("Deleting Docker leftover {Kind} {Id}: {Status} {Error}", leftover.Kind, leftover.Id, result.Status, result.Error);
        return result;
    }

    /// <summary>Deletes every leftover the request covers, each judged afresh. Failures are logged, and show on the page as rows that stay.</summary>
    public async Task DeleteAllAsync(DockerLeftoversBulkDelete request, CancellationToken cancellationToken)
    {
        using var client = DockerClientFactory.Create();
        var reaper = new DockerReaper(client, _owner, message => _logger.LogWarning("Deleting Docker leftovers: {Message}", message));
        var reaped = await reaper.ReapAsync(cancellationToken);

        var deleted = 0;
        foreach (var leftover in CoveredBy(request, reaped.Leftovers))
        {
            var result = await reaper.DeleteLeftoverAsync(new DockerLeftoverRef { Kind = leftover.Kind, Id = leftover.Id }, cancellationToken);
            if (result.Status == DockerLeftoverDeleteStatus.Deleted)
            {
                deleted++;
            }
            else if (result.Status is DockerLeftoverDeleteStatus.Failed or DockerLeftoverDeleteStatus.InUse)
            {
                _logger.LogWarning("Couldn't delete Docker leftover {Kind} {Name}: {Status} {Error}", leftover.Kind, leftover.Name, result.Status, result.Error);
            }
        }
        _logger.LogInformation("Deleted {Count} Docker leftovers made before {CreatedBefore}", deleted, request.CreatedBefore);
    }

    /// <summary>The leftovers a bulk delete covers: made before its cutoff, not by a spared owner, and not in a schema newer than this worker's, whose owner nobody here can judge.</summary>
    internal static IEnumerable<DockerLeftover> CoveredBy(DockerLeftoversBulkDelete request, IEnumerable<DockerLeftover> leftovers)
    {
        var spared = request.SparedOwners.ToHashSet();
        return leftovers.Where(l => l.CreatedAt < request.CreatedBefore && l.Reason != DockerLeftoverReason.NewerSchema && (l.Owner == null || !spared.Contains(l.Owner)));
    }
}
