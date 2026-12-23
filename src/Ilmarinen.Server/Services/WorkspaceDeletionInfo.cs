using Ilmarinen.Database.Entities;
using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>A deletion of a workspace or git mirror via GET /api/workers/workspace-deletions (WorkspaceDeletion says what the members mean).</summary>
public record WorkspaceDeletionInfo
{
    public required Guid Id { get; init; }
    public required Guid WorkerId { get; init; }
    public string? WorkspaceName { get; init; }
    public string? MirrorId { get; init; }
    public string? Repository { get; init; }
    public required DateTime DeletedAt { get; init; }
    public required WorkspaceDeletionReason Reason { get; init; }
    public Guid? JobId { get; init; }
    public Guid? AssignmentId { get; init; }
    public long? FreedBytesEstimate { get; init; }
    public required DateTime LastUsed { get; init; }

    public static WorkspaceDeletionInfo From(WorkspaceDeletion deletion)
    {
        return new WorkspaceDeletionInfo
        {
            Id = deletion.Id,
            WorkerId = deletion.WorkerId,
            WorkspaceName = deletion.WorkspaceName,
            MirrorId = deletion.MirrorId,
            Repository = deletion.Repository,
            DeletedAt = deletion.DeletedAt,
            Reason = deletion.Reason,
            JobId = deletion.JobId,
            AssignmentId = deletion.AssignmentId,
            FreedBytesEstimate = deletion.FreedBytesEstimate,
            LastUsed = deletion.LastUsed
        };
    }
}
