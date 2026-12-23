using Ilmarinen.Protocol.Responses;
using System.Collections.Generic;
using System;

namespace Ilmarinen.Protocol.Requests;

/// <summary>
/// Worker → Server: what became of one assignment. The worker keeps it until the server acknowledges it.
/// </summary>
public record JobOutcome
{
    public required Guid JobId { get; init; }
    public required Guid AssignmentId { get; init; }
    public required JobOutcomeKind Kind { get; init; }

    /// <summary>How the run went; set for Completed.</summary>
    public JobStatus? Status { get; init; }

    public TimeSpan Duration { get; init; }
    public IReadOnlyList<WorkspaceInfo>? Workspaces { get; init; }

    /// <summary>The git mirrors the worker keeps, as in <see cref="WorkerAuthenticate.Mirrors"/>; set for Completed, unless listing them failed.</summary>
    public IReadOnlyList<MirrorInfo>? Mirrors { get; init; }

    /// <summary>What the run worked in and the disk it took; set for Completed.</summary>
    public JobDiskUse? DiskUse { get; init; }

    /// <summary>How long the run spent getting ready; set for Completed. Null from a worker before v4.</summary>
    public JobSetup? Setup { get; init; }

    /// <summary>Free space as the job arrived, before any was made for it, and after the run had cleaned up behind it. Null when it couldn't be read, and from a worker before v4.</summary>
    public long? FreeBytesAtStart { get; init; }
    public long? FreeBytesAtEnd { get; init; }
}
