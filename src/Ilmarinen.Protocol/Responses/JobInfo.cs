using System.Collections.Generic;
using System;

namespace Ilmarinen.Protocol.Responses;

/// <summary>
/// Server → CLI: Job details via HTTP GET /api/jobs/{id}
/// </summary>
public record JobInfo
{
    public required Guid Id { get; init; }
    public required JobStatus Status { get; init; }
    public required string RepoUrl { get; init; }
    public required string Ref { get; init; }
    public string? Commit { get; init; }
    public required string ScriptPath { get; init; }
    public Guid? WorkerId { get; init; }
    public string? WorkerName { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? CompletedAt { get; init; }
    public IReadOnlyList<ArtifactInfo>? Artifacts { get; init; }
    public GitTokenMode GitTokenMode { get; init; }
    public Guid? PipelineId { get; init; }
    public string? PipelineName { get; init; }
    /// <summary>Null when any worker may run the job.</summary>
    public PriorityRef? MinWorkerPriority { get; init; }
    public required PriorityRef Priority { get; init; }
    /// <summary>The server may stop its run and queue it again (<see cref="Requests.JobSubmission.Idempotent"/>); a job that isn't can't be punted.</summary>
    public bool Idempotent { get; init; }
    public bool CanRetry { get; init; }
    public string? RetryBlockedReason { get; init; }

    /// <summary>The job Failed because its worker came back as a new process without it: how far it got isn't known. Not set for one whose worker was revoked, nor for one lost before this was recorded.</summary>
    public bool Lost { get; init; }

    /// <summary>What the run worked in and the disk it took; null until its worker reports it finished.</summary>
    public JobDiskUse? DiskUse { get; init; }

    /// <summary>How much the machine it ran on stalled for want of memory. Only from GET /api/jobs/{id} of a finished job; null otherwise, and when its metrics don't cover enough of a minute or the machine doesn't report stalls. The last few seconds' metrics can arrive just after the job has finished.</summary>
    public JobMemoryStalls? MemoryStalls { get; init; }

    /// <summary>An operator has punted the current run: its worker is stopping it, and the job goes back in the queue once it has.</summary>
    public bool PuntRequested { get; init; }
}
