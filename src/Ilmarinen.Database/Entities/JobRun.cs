using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Database.Entities;

/// <summary>
/// One run of a job, as its worker reported it over (Ilmarinen.Protocol.Requests.JobOutcome): punted and cancelled runs too, whose figures the job itself drops. Written once and kept for good. A run whose worker died with it reports nothing, and has no row.
/// </summary>
public class JobRun
{
    public required Guid AssignmentId { get; set; }
    public required Guid JobId { get; set; }
    public required Guid WorkerId { get; set; }

    // How the run ended, which needn't be how the job did: a punted run is Cancelled, and its job runs again.
    public required JobStatus Status { get; set; }

    // A punt stopped it. A punted run that finished first, or whose job was cancelled before it stopped, doesn't count.
    public bool Punted { get; set; }

    // When the server heard of the end, as Job.CompletedAt is; the duration is by the worker's own clock.
    public DateTime EndedAt { get; set; }
    public double DurationSeconds { get; set; }

    // What the run worked in and the disk it took (JobDiskUse). Job has the same for its latest run, which dispatch learns from. Freshness is about a Named workspace, and false for the other kinds; and a run stopped for want of disk needed more than it is down as using.
    public WorkspaceKind? WorkspaceKind { get; set; }
    public string? WorkspaceName { get; set; }
    public bool? WorkspaceFresh { get; set; }
    public long? DiskUsedBytes { get; set; }
    public bool? StoppedForDisk { get; set; }

    public Job? Job { get; set; }
}
