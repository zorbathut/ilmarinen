using System;

namespace Ilmarinen.Protocol.Responses;

/// <summary>How much the machine a job ran on stalled for want of memory, from the job's metrics. The machine's figures, whatever else was running on it.</summary>
public record JobMemoryStalls
{
    /// <summary>The minute that stalled most. One in which it stalled for much of the time slows a job a lot, but most such jobs still succeed.</summary>
    public required MemoryStall WorstMinute { get; init; }

    /// <summary>The minute up to the last sample; null when too little of it was sampled. For a job lost with its worker, one stalled for much of the time is a likely reason.</summary>
    public required MemoryStall? LastMinute { get; init; }
}

public record MemoryStall
{
    /// <summary>The share of the minute in which every task on the machine that had work was waiting for memory, 0 to 100 (the metrics' psiMemFull).</summary>
    public required double Percent { get; init; }

    /// <summary>When the minute ended, by the worker's clock.</summary>
    public required DateTimeOffset End { get; init; }

    /// <summary>The step most of the minute was in; null before the first.</summary>
    public string? Step { get; init; }

    /// <summary>Whether another Ilmarinen job was running on the machine during the minute; null if that isn't known.</summary>
    public bool? SharedWithOtherJobs { get; init; }
}
