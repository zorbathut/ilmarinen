using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Database.Entities;

/// <summary>
/// One run of a job, as its worker reported it over (Ilmarinen.Protocol.Requests.JobOutcome): punted and cancelled runs too, whose figures the job itself drops. Written once and kept for good. A job's runs stopped for disk are what decides whether it is queued again, and where (JobRepository.GetDiskStopsAsync). A run whose worker died with it reports nothing, and has no row.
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

    // What fetching the repository took, apart from DiskUsedBytes. Null for a run by a worker before protocol v5, whose DiskUsedBytes includes it.
    public long? FetchedBytes { get; set; }

    // It was stopped for disk while fetching. Null from a worker before protocol v5.
    public bool? StoppedInFetch { get; set; }

    // Free space as the job arrived, before any was made for it, and once the run had cleaned up behind it. These and the setup times are null from a worker before protocol v4.
    public long? FreeBytesAtStart { get; set; }
    public long? FreeBytesAtEnd { get; set; }

    // How long it spent getting ready (JobSetup): the whole, and each phase, null for one it never reached.
    public double? SetupSeconds { get; set; }
    public double? MakeRoomSeconds { get; set; }
    public double? FetchSeconds { get; set; }
    public double? LoadScriptSeconds { get; set; }
    public double? CheckoutSeconds { get; set; }

    public Job? Job { get; set; }
}
