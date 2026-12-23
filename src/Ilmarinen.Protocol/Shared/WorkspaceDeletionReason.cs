namespace Ilmarinen.Protocol;

/// <summary>Why a worker deleted a workspace or git mirror. Stored as numbers: append only.</summary>
public enum WorkspaceDeletionReason
{
    /// <summary>Someone asked for it, on the worker's page or through the API.</summary>
    Asked,

    /// <summary>To make room for a job that works in something else.</summary>
    MakeRoom,

    /// <summary>The job's own workspace, which there wasn't room to reuse, so the job makes it again.</summary>
    StartFresh
}
