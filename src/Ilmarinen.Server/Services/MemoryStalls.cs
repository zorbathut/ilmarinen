using Ilmarinen.Protocol.Metrics;
using Ilmarinen.Protocol.Responses;
using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>Reads out of a job's metrics how much its machine stalled for want of memory (<see cref="JobMemoryStalls"/>).</summary>
public static class MemoryStalls
{
    /// <summary>A minute stalled at least this much, in percent, is worth pointing out: about one job in twenty had one when this was chosen, among them every job lost to a machine that ran out of memory.</summary>
    public const double HeavyPercent = 40;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>How long before it a sample speaks for at most: its figure is itself an average over the last ten seconds.</summary>
    private static readonly TimeSpan SampleReach = TimeSpan.FromSeconds(10);

    /// <summary>How much of a minute the samples have to speak for. No more than half, since a worker on a stalled machine samples late and seldom, and that is the minute that matters. Samples half a minute or more apart still cover too little, whether the machine or the sampling interval spaces them so.</summary>
    private static readonly TimeSpan MinCovered = TimeSpan.FromSeconds(30);

    /// <summary>Null when no minute is covered well enough, or the machine doesn't report stalls.</summary>
    public static JobMemoryStalls? Of(IEnumerable<MetricsRecord> records)
    {
        var samples = records.OfType<SampleRecord>().Where(s => s.Host?.PsiMemFull != null).OrderBy(s => s.Ts).ToList();
        var minutes = Enumerable.Range(0, samples.Count).Select(i => MinuteUpTo(samples, i)).ToList();
        var worst = minutes.OfType<MemoryStall>().MaxBy(m => m.Percent);
        return worst == null ? null : new JobMemoryStalls { WorstMinute = worst, LastMinute = minutes[^1] };
    }

    /// <summary>The minute that ends at this sample. Each sample counts for the time since the one before it, so the few from a stalled worker weigh as much as the many from a healthy one.</summary>
    private static MemoryStall? MinuteUpTo(IReadOnlyList<SampleRecord> samples, int last)
    {
        var end = samples[last].Ts;
        var parts = new List<(SampleRecord Sample, double Seconds)>();
        for (var i = last; i > 0 && samples[i].Ts > end - Window; i--)
        {
            var from = new[] { samples[i - 1].Ts, samples[i].Ts - SampleReach, end - Window }.Max();
            parts.Add((samples[i], (samples[i].Ts - from).TotalSeconds));
        }

        var covered = parts.Sum(p => p.Seconds);
        if (covered < MinCovered.TotalSeconds)
        {
            return null;
        }

        return new MemoryStall
        {
            Percent = parts.Sum(p => p.Seconds * p.Sample.Host!.PsiMemFull!.Value) / covered,
            End = end,
            Step = parts.GroupBy(p => p.Sample.Step).MaxBy(g => g.Sum(p => p.Seconds))!.Key,
            SharedWithOtherJobs = parts.Any(p => p.Sample.Cotenants > 0) ? true : parts.Any(p => p.Sample.Cotenants == null) ? null : false
        };
    }
}
