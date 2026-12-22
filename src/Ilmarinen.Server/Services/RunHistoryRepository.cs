using Ilmarinen.Database.Entities;
using Ilmarinen.Database;
using Ilmarinen.Protocol.Requests;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>What workers did, kept for looking back on: rows written once and never changed, which nothing the server decides goes by. Saving is find-then-add, so callers hold the worker's session lock.</summary>
public class RunHistoryRepository
{
    private readonly IlmarinenDbContext _db;

    public RunHistoryRepository(IlmarinenDbContext db)
    {
        _db = db;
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
