namespace Ilmarinen.Protocol;

/// <summary>The process that made a Docker object, as its owner labels name it. A PID means something only within its PID namespace, and only together with the process's start time, since PIDs are reused.</summary>
public record DockerOwnerInfo
{
    /// <summary>Boot ID and PID namespace, e.g. "…/pid:[4026531836]".</summary>
    public required string PidNamespace { get; init; }
    public required int Pid { get; init; }

    /// <summary>The process's start time in clock ticks since boot; null for a legacy label, which didn't record it.</summary>
    public long? StartTicks { get; init; }

    /// <summary>The container the process ran in, if any.</summary>
    public string? ContainerId { get; init; }
}
