using System;

namespace Ilmarinen.Database.Entities;

/// <summary>
/// The size of a repository's git mirror, as last measured on any worker: what a worker without one will have to fetch. Kept once the mirrors themselves are gone, which is when it is wanted.
/// </summary>
public class MirrorSizeRecord
{
    // Ilmarinen.Protocol.MirrorId of the repository's URL.
    public required string MirrorId { get; set; }

    // More than was measured, after a fetch ran out of disk and showed it to be too little; the next measurement replaces that.
    public long Bytes { get; set; }
    public DateTime MeasuredAt { get; set; }
}
