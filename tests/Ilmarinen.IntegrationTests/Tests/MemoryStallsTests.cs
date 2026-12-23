using Ilmarinen.Protocol.Metrics;
using Ilmarinen.Server.Services;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>How much a job's machine stalled for want of memory, minute by minute, from the job's samples.</summary>
[TestFixture]
public class MemoryStallsTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-23T12:00:00Z");

    private static SampleRecord Sample(double seconds, double? stalled, string? step = "test", int? cotenants = 0)
    {
        return new SampleRecord { Ts = T0.AddSeconds(seconds), IntervalSeconds = 2, Phase = "pipeline", Step = step, Cotenants = cotenants, Host = new HostFigures { PsiMemFull = stalled } };
    }

    /// <summary>A sample every two seconds from one moment up to, not including, another.</summary>
    private static IEnumerable<SampleRecord> Every2(int from, int to, double? stalled, string? step = "test", int? cotenants = 0)
    {
        return Enumerable.Range(0, (to - from) / 2).Select(i => Sample(from + i * 2, stalled, step, cotenants));
    }

    [Test]
    public void TheWorstMinute_IsFound_WithItsEndItsStepAndWhetherTheMachineWasShared()
    {
        var stalls = MemoryStalls.Of([.. Every2(0, 100, 0, "build"), .. Every2(100, 160, 80, "test", cotenants: 1), .. Every2(160, 300, 0, "pack")])!;

        Assert.That(stalls.WorstMinute.Percent, Is.EqualTo(80).Within(3));
        Assert.That(stalls.WorstMinute.End, Is.EqualTo(T0.AddSeconds(158)));
        Assert.That((stalls.WorstMinute.Step, stalls.WorstMinute.SharedWithOtherJobs), Is.EqualTo(("test", (bool?)true)));
        Assert.That((stalls.LastMinute!.Percent, stalls.LastMinute.Step, stalls.LastMinute.SharedWithOtherJobs), Is.EqualTo((0d, "pack", (bool?)false)));
    }

    [Test]
    public void ASpikeOfAFewSeconds_IsNotAHeavyMinute()
    {
        var stalls = MemoryStalls.Of([.. Every2(0, 100, 0), .. Every2(100, 110, 100), .. Every2(110, 200, 0)])!;

        Assert.That(stalls.WorstMinute.Percent, Is.LessThan(MemoryStalls.HeavyPercent));
    }

    [Test]
    public void AFewSecondsOfSamples_SayNothing()
    {
        Assert.That(MemoryStalls.Of(Every2(0, 20, 100)), Is.Null);
        Assert.That(MemoryStalls.Of([]), Is.Null);
    }

    [Test]
    public void AStalledWorkersFewSamples_WeighAsMuchAsAHealthyOnesMany()
    {
        // Thirty seconds of each, sampled fifteen times and three
        var stalls = MemoryStalls.Of([.. Every2(0, 32, 0), Sample(40, 90), Sample(50, 90), Sample(60, 90)])!;

        Assert.That(stalls.LastMinute!.Percent, Is.EqualTo(45).Within(2));
    }

    [Test]
    public void ALastMinuteMostlyUnsampled_IsUnknown_AndTheWorstStillKnown()
    {
        var stalls = MemoryStalls.Of([.. Every2(0, 120, 50), Sample(400, 95)])!;

        Assert.That(stalls.LastMinute, Is.Null);
        Assert.That(stalls.WorstMinute.Percent, Is.EqualTo(50).Within(0.01));
    }

    [Test]
    public void TheWorstMinute_IsNeverBelowTheLast()
    {
        var random = new Random(1);
        for (var round = 0; round < 200; round++)
        {
            var at = 0.0;
            var samples = Enumerable.Range(0, random.Next(2, 120)).Select(_ => Sample(at += random.Next(1, 25), random.Next(0, 101))).ToList();
            if (MemoryStalls.Of(samples) is { LastMinute: { } last } stalls)
            {
                Assert.That(stalls.WorstMinute.Percent, Is.GreaterThanOrEqualTo(last.Percent));
            }
        }
    }

    [Test]
    public void SamplesWithoutStallFigures_AreLeftOut_AndAMachineWithNoneSaysNothing()
    {
        // A step's end adds a sample with no host figures
        var bare = Every2(1, 121, null).Select(s => s with { Host = null });
        Assert.That(MemoryStalls.Of([.. Every2(0, 120, 70), .. bare])!.WorstMinute.Percent, Is.EqualTo(70).Within(0.01));

        Assert.That(MemoryStalls.Of(Every2(0, 120, null)), Is.Null);
        Assert.That(MemoryStalls.Of(Every2(0, 120, 5, cotenants: null))!.WorstMinute.SharedWithOtherJobs, Is.Null);
    }
}
