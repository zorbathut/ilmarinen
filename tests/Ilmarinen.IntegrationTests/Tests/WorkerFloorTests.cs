using Ilmarinen.Protocol.Requests;
using Ilmarinen.Server.Services;
using Ilmarinen.Server;
using NUnit.Framework;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>The floor of free space a worker keeps: the one set for it on the server, the default, or for a worker before v4 the one it reports; and how an operator types one.</summary>
[TestFixture]
public class WorkerFloorTests
{
    private const long Gb = 1L << 30;

    private static DiskSpaceReport Report(long? floor)
    {
        return new DiskSpaceReport { FreeBytes = 100 * Gb, TotalBytes = 1000 * Gb, MinFreeBytes = floor };
    }

    [Test]
    public void Of_ACurrentWorker_IsTheSettingElseTheDefault()
    {
        Assert.That(WorkerFloor.Of(null, 3 * Gb, 4), Is.EqualTo(3 * Gb), "no report yet");
        Assert.That(WorkerFloor.Of(Report(null), 3 * Gb, 4), Is.EqualTo(3 * Gb));
        Assert.That(WorkerFloor.Of(Report(null), 0, 4), Is.EqualTo(0), "a floor of nothing is a floor");
        Assert.That(WorkerFloor.Of(null, null, 4), Is.EqualTo(WorkerFloor.DefaultBytes));
        Assert.That(WorkerFloor.Of(Report(null), null, 5), Is.EqualTo(WorkerFloor.DefaultBytes));
        Assert.That(WorkerFloor.Of(Report(5 * Gb), 3 * Gb, 4), Is.EqualTo(3 * Gb), "a floor it reported before it updated no longer counts");
        Assert.That(WorkerFloor.SourceOf(Report(5 * Gb), 3 * Gb, 4), Is.EqualTo(WorkerFloorSource.Set));
        Assert.That(WorkerFloor.SourceOf(null, null, 4), Is.EqualTo(WorkerFloorSource.Default));
    }

    [Test]
    public void AWorkerBeforeV4_IsJudgedByTheFloorItReports()
    {
        Assert.That(WorkerFloor.Of(Report(5 * Gb), 30 * Gb, 3), Is.EqualTo(5 * Gb), "it keeps its own, whatever is set for it");
        Assert.That(WorkerFloor.Of(Report(5 * Gb), null, 1), Is.EqualTo(5 * Gb));
        Assert.That(WorkerFloor.Of(Report(5 * Gb), 30 * Gb, null), Is.EqualTo(5 * Gb), "not connected since versions were recorded: older still");
        Assert.That(WorkerFloor.SourceOf(Report(5 * Gb), 30 * Gb, 3), Is.EqualTo(WorkerFloorSource.Worker));
        Assert.That(WorkerFloor.Of(null, 30 * Gb, 3), Is.EqualTo(30 * Gb), "until it reports, nothing better is known");
    }

    [TestCase("50", 50.0)]
    [TestCase(" 2.5 ", 2.5)]
    [TestCase("0", 0.0)]
    [TestCase("1000000", 1_000_000.0)]
    public void ParseGb_Accepts(string text, double gb)
    {
        Assert.That(WorkerFloor.ParseGb(text), Is.EqualTo((long)(gb * Gb)));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void ParseGb_Blank_IsTheDefault(string? text)
    {
        Assert.That(WorkerFloor.ParseGb(text), Is.Null);
    }

    [TestCase("lots")]
    [TestCase("5 GB")]
    [TestCase("2,5")]
    [TestCase("-1")]
    [TestCase("1000000.5")]
    [TestCase("NaN")]
    [TestCase("Infinity")]
    public void ParseGb_Refuses(string text)
    {
        Assert.That(() => WorkerFloor.ParseGb(text), Throws.TypeOf<InvalidSubmissionException>());
    }
}
