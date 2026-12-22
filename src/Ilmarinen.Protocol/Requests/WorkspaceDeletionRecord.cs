using System;

namespace Ilmarinen.Protocol.Requests;

/// <summary>
/// Worker → Server: a workspace the worker deleted, for the history. Buffered with the log output while the server can't be reached, so it may arrive late and more than once, and is lost if the worker's process ends first or the buffer overflows; what the server believes the worker holds goes by <see cref="IWorkerHub.WorkspaceDeleted"/> instead.
/// </summary>
public record WorkspaceDeletionRecord
{
    /// <summary>Names this deletion, so that one sent twice is stored once.</summary>
    public required Guid Id { get; init; }

    public required string WorkspaceName { get; init; }

    /// <summary>By the worker's clock.</summary>
    public required DateTimeOffset DeletedAt { get; init; }

    public required WorkspaceDeletionReason Reason { get; init; }

    /// <summary>The job it was deleted for, and which run of it; null when Asked.</summary>
    public Guid? JobId { get; init; }
    public Guid? AssignmentId { get; init; }

    /// <summary>The space deleting it was expected to free, as last measured; null if it hadn't been since the worker started.</summary>
    public long? FreedBytesEstimate { get; init; }

    public required DateTimeOffset LastUsed { get; init; }
}
