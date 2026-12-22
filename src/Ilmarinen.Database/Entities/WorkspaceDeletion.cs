using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Database.Entities;

/// <summary>A workspace a worker deleted (Ilmarinen.Protocol.Requests.WorkspaceDeletionRecord). Kept for good, also once the worker is removed or the run punted. Workers before protocol v4 don't say what they delete, so theirs are missing.</summary>
public class WorkspaceDeletion
{
    // Minted by the worker.
    public required Guid Id { get; set; }
    public required Guid WorkerId { get; set; }
    public required string WorkspaceName { get; set; }

    // By the worker's clock: the record can arrive long after.
    public DateTime DeletedAt { get; set; }
    public WorkspaceDeletionReason Reason { get; set; }

    // The run it was deleted for; both null when it was asked for. JobId alone is null for a job the server doesn't have.
    public Guid? JobId { get; set; }
    public Guid? AssignmentId { get; set; }

    // The space it was expected to free, as the worker last measured it; null if it hadn't.
    public long? FreedBytesEstimate { get; set; }
    public DateTime LastUsed { get; set; }

    public Job? Job { get; set; }
}
