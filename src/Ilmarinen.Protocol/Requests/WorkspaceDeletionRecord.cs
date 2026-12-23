using System;

namespace Ilmarinen.Protocol.Requests;

/// <summary>
/// Worker → Server: a workspace or git mirror the worker deleted, for the history. Buffered with the log output while the server can't be reached, so it may arrive late and more than once, and is lost if the worker's process ends first or the buffer overflows; what the server believes the worker holds goes by <see cref="IWorkerHub.WorkspaceDeleted"/> and <see cref="IWorkerHub.MirrorDeleted"/> instead.
/// </summary>
public record WorkspaceDeletionRecord
{
    /// <summary>Names this deletion, so that one sent twice is stored once.</summary>
    public required Guid Id { get; init; }

    /// <summary>The workspace; null for a mirror.</summary>
    public string? WorkspaceName { get; init; }

    /// <summary>The git mirror (<see cref="MirrorInfo.Id"/>); null for a workspace.</summary>
    public string? MirrorId { get; init; }

    /// <summary>The repository the mirror was of, if known (<see cref="MirrorInfo.Repository"/>); null for a workspace.</summary>
    public string? Repository { get; init; }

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
