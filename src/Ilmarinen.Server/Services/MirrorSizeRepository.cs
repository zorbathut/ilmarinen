using Ilmarinen.Database;
using Ilmarinen.Protocol.Requests;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>How big each repository's git mirror was when last measured (MirrorSizeRecord), by <see cref="Protocol.MirrorId"/>.</summary>
public class MirrorSizeRepository
{
    private readonly IlmarinenDbContext _db;

    public MirrorSizeRepository(IlmarinenDbContext db)
    {
        _db = db;
    }

    /// <summary>Takes a worker's measurements, leaving out mirrors it couldn't measure. The latest wins, whichever worker it is from. In one statement each: two workers can report one repository at once.</summary>
    public async Task SaveMeasuredAsync(IReadOnlyDictionary<string, MirrorSize?> sizes)
    {
        var now = DateTime.UtcNow;
        foreach (var (id, size) in sizes.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (size != null)
            {
                await _db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MirrorSizes" ("MirrorId", "Bytes", "MeasuredAt") VALUES ({id}, {size.TotalBytes}, {now})
                    ON CONFLICT ("MirrorId") DO UPDATE SET "Bytes" = excluded."Bytes", "MeasuredAt" = excluded."MeasuredAt"
                    """);
            }
        }
    }

    /// <summary>A fetch ran out of disk having got <paramref name="fetchedBytes"/>, so it needed more: the size is taken to be twice that, unless it is known to be larger still. Until it is next measured, so a repository that keeps running out asks for more each time.</summary>
    public async Task RaiseAsync(string mirrorId, long fetchedBytes)
    {
        var now = DateTime.UtcNow;
        var bytes = fetchedBytes * 2;
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MirrorSizes" ("MirrorId", "Bytes", "MeasuredAt") VALUES ({mirrorId}, {bytes}, {now})
            ON CONFLICT ("MirrorId") DO UPDATE SET "Bytes" = GREATEST("MirrorSizes"."Bytes", excluded."Bytes")
            """);
    }

    /// <summary>The known sizes among these mirrors.</summary>
    public async Task<IReadOnlyDictionary<string, long>> GetAsync(IEnumerable<string> mirrorIds)
    {
        var ids = mirrorIds.Distinct().ToList();
        return await _db.MirrorSizes.Where(m => ids.Contains(m.MirrorId)).ToDictionaryAsync(m => m.MirrorId, m => m.Bytes);
    }
}
