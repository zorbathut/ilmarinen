using Ilmarinen.Protocol;

namespace Ilmarinen.Server.Services;

public enum JobUpdateStatus
{
    Updated,
    NotFound,

    /// <summary>It asked for new priorities, and the job is no longer queued.</summary>
    NotQueued,

    /// <summary>It asked to change whether the job is idempotent, and the job is over.</summary>
    Finished,

    /// <summary>It asked to take the idempotent mark off a job whose run is being stopped to be run again.</summary>
    PuntPending
}

/// <summary>How a change to a job went. <see cref="Current"/> is the job's status when it was refused; <see cref="MarkChanged"/> says whether the job's idempotent mark is now another than before.</summary>
public sealed record JobUpdateResult(JobUpdateStatus Status, JobStatus? Current = null, bool MarkChanged = false);
