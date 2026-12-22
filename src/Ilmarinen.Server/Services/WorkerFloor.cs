using Ilmarinen.Protocol.Requests;
using System.Globalization;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>Where the floor a worker keeps free comes from.</summary>
public enum WorkerFloorSource
{
    /// <summary>The server's default, <see cref="WorkerFloor.DefaultBytes"/>: nobody has set one for the worker.</summary>
    Default,

    /// <summary>Set for the worker on its page.</summary>
    Set,

    /// <summary>The worker's own configuration: it speaks a protocol before v4, which doesn't take its floor from the server.</summary>
    Worker
}

/// <summary>The floor of free space a worker keeps on its workspace filesystem: dispatch sends it no job that would need it to go lower, and the worker makes room up to it before a job and stops a job that takes free space below it. Set per worker on the server (<c>Workers.MinFreeBytes</c>), and sent to the worker with each job.</summary>
public static class WorkerFloor
{
    /// <summary>The floor of a worker nobody has set one for.</summary>
    public const long DefaultBytes = 50L << 30;

    /// <summary>The most a floor may be set to, in GB: beyond any disk, so only a typo gets there.</summary>
    public const double MaxGb = 1_000_000;

    /// <summary>The first worker protocol version whose workers keep the floor their jobs carry (<c>JobAssignment.MinFreeBytes</c>) rather than their own.</summary>
    public const int TakenFromServerFromVersion = 4;

    /// <summary>
    /// The floor in effect for a worker, given its latest disk report, the floor set for it (null for none), and the protocol version it last connected with (<c>Workers.ProtocolVersion</c>; null if it hasn't connected since versions were recorded).
    ///
    /// A worker before <see cref="TakenFromServerFromVersion"/> keeps the floor of its own configuration, which it reports, and ignores the one its jobs carry, so it is judged by what it reports, once it has. The one reader of <see cref="DiskSpaceReport.MinFreeBytes"/>; retired with v3 (COMPAT.md).
    /// </summary>
    public static long Of(DiskSpaceReport? report, long? setting, int? protocolVersion)
    {
        return OwnFloor(report, protocolVersion) ?? setting ?? DefaultBytes;
    }

    public static WorkerFloorSource SourceOf(DiskSpaceReport? report, long? setting, int? protocolVersion)
    {
        return OwnFloor(report, protocolVersion) != null ? WorkerFloorSource.Worker
            : setting != null ? WorkerFloorSource.Set
            : WorkerFloorSource.Default;
    }

    private static long? OwnFloor(DiskSpaceReport? report, int? protocolVersion)
    {
        return protocolVersion is { } version && version >= TakenFromServerFromVersion ? null : report?.MinFreeBytes;
    }

    /// <summary>A floor as an operator types it, in GB (1024³ bytes, as the site shows sizes), decimals allowed; blank for the default. Refuses anything else with an <see cref="InvalidSubmissionException"/>.</summary>
    public static long? ParseGb(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) || !double.IsFinite(gb))
        {
            throw new InvalidSubmissionException($"'{text.Trim()}' isn't a number of GB.");
        }
        if (gb < 0 || gb > MaxGb)
        {
            throw new InvalidSubmissionException($"A floor must be from 0 to {MaxGb:N0} GB; got {text.Trim()}.");
        }
        return (long)Math.Round(gb * (1L << 30));
    }
}
