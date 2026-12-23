using Ilmarinen.Database.Entities;
using Ilmarinen.Database;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>What workers did, kept for looking back on: rows written once and never changed. The server decides nothing by them but what becomes of a job stopped for disk, which its earlier such runs say (<see cref="JobRepository.GetDiskStopsAsync"/>). Saving is find-then-add, so callers hold the worker's session lock.</summary>
public class RunHistoryRepository
{
    private readonly IlmarinenDbContext _db;

    public RunHistoryRepository(IlmarinenDbContext db)
    {
        _db = db;
    }

    /// <summary>Stores a run its worker reported over, unless it is stored already or its job isn't: an outcome for a job the server doesn't have is acknowledged and dropped, or the worker would send it for ever. Returns whether it stored it.</summary>
    public async Task<bool> SaveRunAsync(Guid workerId, JobOutcome outcome, JobStatus status, bool punted)
    {
        if (await _db.JobRuns.AnyAsync(r => r.AssignmentId == outcome.AssignmentId) || !await _db.Jobs.AnyAsync(j => j.Id == outcome.JobId))
        {
            return false;
        }

        _db.JobRuns.Add(new JobRun
        {
            AssignmentId = outcome.AssignmentId,
            JobId = outcome.JobId,
            WorkerId = workerId,
            Status = status,
            Punted = punted,
            EndedAt = DateTime.UtcNow,
            DurationSeconds = outcome.Duration.TotalSeconds,
            WorkspaceKind = outcome.DiskUse?.WorkspaceKind,
            WorkspaceName = outcome.DiskUse?.WorkspaceName,
            WorkspaceFresh = outcome.DiskUse?.WorkspaceFresh,
            DiskUsedBytes = outcome.DiskUse?.UsedBytes,
            StoppedForDisk = outcome.DiskUse?.StoppedForDisk,
            FetchedBytes = outcome.DiskUse?.FetchedBytes,
            StoppedInFetch = outcome.DiskUse?.StoppedInFetch,
            FreeBytesAtStart = outcome.FreeBytesAtStart,
            FreeBytesAtEnd = outcome.FreeBytesAtEnd,
            SetupSeconds = outcome.Setup?.TotalSeconds,
            MakeRoomSeconds = outcome.Setup?.MakeRoomSeconds,
            FetchSeconds = outcome.Setup?.FetchSeconds,
            LoadScriptSeconds = outcome.Setup?.LoadScriptSeconds,
            CheckoutSeconds = outcome.Setup?.CheckoutSeconds
        });
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>The runs that ended at or after <paramref name="since"/>, newest first.</summary>
    public async Task<IReadOnlyList<JobRun>> GetRunsAsync(DateTimeOffset since)
    {
        var from = since.UtcDateTime;
        return await _db.JobRuns.AsNoTracking().Where(r => r.EndedAt >= from).OrderByDescending(r => r.EndedAt).ThenBy(r => r.AssignmentId).ToListAsync();
    }

    /// <summary>Stores a deletion, unless it is stored already. One for a job the server doesn't have (its database restored from a backup, say) is stored without naming the job: refused, it would fail the worker's reconnects until the worker gave it up.</summary>
    public async Task SaveDeletionAsync(Guid workerId, WorkspaceDeletionRecord record)
    {
        if (await _db.WorkspaceDeletions.AnyAsync(d => d.Id == record.Id))
        {
            return;
        }

        var jobKnown = await _db.Jobs.AnyAsync(j => j.Id == record.JobId);
        _db.WorkspaceDeletions.Add(new WorkspaceDeletion
        {
            Id = record.Id,
            WorkerId = workerId,
            WorkspaceName = record.WorkspaceName,
            MirrorId = record.MirrorId,
            Repository = record.Repository,
            DeletedAt = record.DeletedAt.UtcDateTime,
            Reason = record.Reason,
            JobId = jobKnown ? record.JobId : null,
            AssignmentId = record.AssignmentId,
            FreedBytesEstimate = record.FreedBytesEstimate,
            LastUsed = record.LastUsed.UtcDateTime
        });
        await _db.SaveChangesAsync();
    }

    /// <summary>The deletions made at or after <paramref name="since"/>, newest first.</summary>
    public async Task<IReadOnlyList<WorkspaceDeletion>> GetDeletionsAsync(DateTimeOffset since)
    {
        var from = since.UtcDateTime;
        return await _db.WorkspaceDeletions.AsNoTracking().Where(d => d.DeletedAt >= from).OrderByDescending(d => d.DeletedAt).ThenBy(d => d.Id).ToListAsync();
    }
}
