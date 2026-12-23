using Ilmarinen.Database.Entities;
using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>A run via GET /api/jobs/runs (JobRun says what the members mean).</summary>
public record JobRunInfo
{
    public required Guid AssignmentId { get; init; }
    public required Guid JobId { get; init; }
    public required Guid WorkerId { get; init; }
    public required JobStatus Status { get; init; }
    public bool Punted { get; init; }
    public required DateTime EndedAt { get; init; }
    public required double DurationSeconds { get; init; }
    public WorkspaceKind? WorkspaceKind { get; init; }
    public string? WorkspaceName { get; init; }
    public bool? WorkspaceFresh { get; init; }
    public long? DiskUsedBytes { get; init; }
    public bool? StoppedForDisk { get; init; }
    public long? FetchedBytes { get; init; }
    public bool? StoppedInFetch { get; init; }
    public long? FreeBytesAtStart { get; init; }
    public long? FreeBytesAtEnd { get; init; }
    public double? SetupSeconds { get; init; }
    public double? MakeRoomSeconds { get; init; }
    public double? FetchSeconds { get; init; }
    public double? LoadScriptSeconds { get; init; }
    public double? CheckoutSeconds { get; init; }

    public static JobRunInfo From(JobRun run)
    {
        return new JobRunInfo
        {
            AssignmentId = run.AssignmentId,
            JobId = run.JobId,
            WorkerId = run.WorkerId,
            Status = run.Status,
            Punted = run.Punted,
            EndedAt = run.EndedAt,
            DurationSeconds = run.DurationSeconds,
            WorkspaceKind = run.WorkspaceKind,
            WorkspaceName = run.WorkspaceName,
            WorkspaceFresh = run.WorkspaceFresh,
            DiskUsedBytes = run.DiskUsedBytes,
            StoppedForDisk = run.StoppedForDisk,
            FetchedBytes = run.FetchedBytes,
            StoppedInFetch = run.StoppedInFetch,
            FreeBytesAtStart = run.FreeBytesAtStart,
            FreeBytesAtEnd = run.FreeBytesAtEnd,
            SetupSeconds = run.SetupSeconds,
            MakeRoomSeconds = run.MakeRoomSeconds,
            FetchSeconds = run.FetchSeconds,
            LoadScriptSeconds = run.LoadScriptSeconds,
            CheckoutSeconds = run.CheckoutSeconds
        };
    }
}
