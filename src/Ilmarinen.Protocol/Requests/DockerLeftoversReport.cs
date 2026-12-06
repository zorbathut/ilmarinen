using System.Collections.Generic;
using System;

namespace Ilmarinen.Protocol.Requests;

/// <summary>
/// Worker → Server: the Docker objects the worker's last sweep of its daemon could prove neither dead nor alive, for an operator to look at and delete. Sent after every sweep, after a deletion, and on resume.
/// </summary>
public record DockerLeftoversReport
{
    /// <summary>The daemon's ID (docker info), so workers sharing a daemon can be told apart from workers that see the same kind of leftovers on their own.</summary>
    public required string DaemonId { get; init; }

    /// <summary>The worker process itself, as it labels what it makes: an item another worker reports with this owner is this worker's live work. Null off Linux, where it labels nothing.</summary>
    public DockerOwnerInfo? Reporter { get; init; }

    public required DateTimeOffset SweptAt { get; init; }

    /// <summary>Oldest first: at most <see cref="MaxLeftovers"/> of them, and no more than fit in <see cref="MaxRowBytes"/>, which keeps the report under SignalR's 32 KB message size limit.</summary>
    public required IReadOnlyList<DockerLeftover> Leftovers { get; init; }

    /// <summary>How many leftovers the sweep found, including those beyond the list's cap.</summary>
    public required int TotalCount { get; init; }

    public const int MaxLeftovers = 50;

    /// <summary>The rows' share of the report, serialized; the rest of the 32 KB is headroom for the envelope.</summary>
    public const int MaxRowBytes = 24 * 1024;
}

public record DockerLeftover
{
    public required DockerLeftoverKind Kind { get; init; }

    /// <summary>The container's or network's ID, or the image's tag: what a delete request names it by.</summary>
    public required string Id { get; init; }

    /// <summary>The container's or network's name, or the image's tag.</summary>
    public required string Name { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
    public required DockerLeftoverReason Reason { get; init; }

    /// <summary>Who made it, when its labels say.</summary>
    public DockerOwnerInfo? Owner { get; init; }

    /// <summary>For a network, how many containers are on it; deleting the network removes them too.</summary>
    public int? MemberCount { get; init; }

    /// <summary>For an image, its size.</summary>
    public long? SizeBytes { get; init; }
}
