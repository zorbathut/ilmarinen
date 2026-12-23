using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>What a script's next run will want of a worker's disk, from its latest runs.</summary>
[TestFixture]
public class DiskEstimateTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long NoCap = long.MaxValue;

    private static DiskRun Named(string name, long usedGb = 0, bool fresh = false, bool stopped = false, bool succeeded = true)
    {
        return new DiskRun(WorkspaceKind.Named, name, fresh, usedGb * Gb, stopped, false, succeeded && !stopped);
    }

    private static DiskRun EphemeralRun(long usedGb)
    {
        return new DiskRun(WorkspaceKind.Ephemeral, null, false, usedGb * Gb, false, false, true);
    }

    private static readonly DiskRun Ephemeral = EphemeralRun(0);

    private static WorkerDisk Worker(long? freeGb, params (string Name, long? Gb)[] workspaces)
    {
        var disk = freeGb is { } free ? new DiskSpaceReport { FreeBytes = free * Gb, TotalBytes = 1000 * Gb } : null;
        return new WorkerDisk(Guid.NewGuid(), disk, 5 * Gb, workspaces.ToDictionary(w => w.Name, w => w.Gb * Gb), new Dictionary<string, long?>());
    }

    private static IReadOnlyCollection<DispatchWorker> Fleet(params WorkerDisk[] disks)
    {
        return disks.Select(d => new DispatchWorker(1, d)).ToList();
    }

    [Test]
    public void ACap_LeavesOutWorkersOfTooLowAPriority()
    {
        DispatchWorker[] fleet = [new(1, Worker(500, ("ws", 70))), new(2, Worker(100))];

        Assert.That(DiskEstimate.NeedsOnFleet([EphemeralRun(900)], null, 0, 2, fleet).WithMirror.FreshBytes, Is.EqualTo(95 * Gb));
        Assert.That(DiskEstimate.NeedsOnFleet([Named("ws", 3)], null, 0, 2, fleet).WithMirror.FreshBytes, Is.EqualTo(73 * Gb), "what is known of the workspace's size still counts");
    }

    [Test]
    public void PredictedWorkspace_IsTheLatestRunsWorkspace()
    {
        Assert.That(DiskEstimate.PredictedWorkspace([Named("new"), Named("old")]), Is.EqualTo("new"));
        Assert.That(DiskEstimate.PredictedWorkspace([Ephemeral, Named("old")]), Is.Null, "the script stopped using one");
        Assert.That(DiskEstimate.PredictedWorkspace([]), Is.Null);
    }

    [Test]
    public void Need_IsTheMostAnyRecentRunTook_NotATypicalOne()
    {
        var need = DiskEstimate.Need([Named("ws", 2), Named("ws", 30), Named("ws", 3)], 0, 0, NoCap);

        Assert.That(need.ReuseBytes, Is.EqualTo(30 * Gb));
    }

    [Test]
    public void Need_ARunStoppedForDisk_CountsDouble()
    {
        var need = DiskEstimate.Need([Named("ws", 20, stopped: true), Named("ws", 30)], 0, 0, NoCap);

        Assert.That(need.ReuseBytes, Is.EqualTo(40 * Gb));
    }

    [Test]
    public void Need_Afresh_PrefersAFreshRunThatWentTheDistance_ToOneThatFailedEarly()
    {
        var need = DiskEstimate.Need([Named("ws", 5), Named("ws", 1, fresh: true, succeeded: false), Named("ws", 20, fresh: true)], knownWorkspaceBytes: 50 * Gb, 0, NoCap);

        Assert.That(need.FreshBytes, Is.EqualTo(20 * Gb));
        Assert.That(DiskEstimate.Need([Named("ws", 5), Named("ws", 1, fresh: true, succeeded: false)], 50 * Gb, 0, NoCap).FreshBytes, Is.EqualTo(1 * Gb), "too little, if so, gets stopped for disk and counts double next time");
    }

    [Test]
    public void Need_Afresh_WithNoFreshRunAtAll_IsReuseAndTheWorkspace()
    {
        var need = DiskEstimate.Need([Named("ws", 5), Named("ws", 3)], knownWorkspaceBytes: 50 * Gb, 0, NoCap);

        Assert.That(need, Is.EqualTo(new DiskNeed(5 * Gb, 55 * Gb)));
    }

    [Test]
    public void Need_ARunStoppedBeforeUsingAnything_DoesntCountAsGoingTheDistance()
    {
        var need = DiskEstimate.Need([Named("ws", 0, fresh: true, stopped: true), Named("ws", 20, fresh: true, succeeded: false)], 0, 0, NoCap);

        Assert.That(need.FreshBytes, Is.EqualTo(20 * Gb));
    }

    [Test]
    public void Need_Afresh_IsWhatAFreshRunThatWentTheDistanceTook_EvenBelowTheWorkspacesGrownSize()
    {
        // A persistent workspace gathers build output run after run; making it afresh doesn't make all that again.
        var need = DiskEstimate.Need([Named("ws", 2), Named("ws", 20, fresh: true)], knownWorkspaceBytes: 53 * Gb, 0, NoCap);

        Assert.That(need, Is.EqualTo(new DiskNeed(2 * Gb, 20 * Gb)));
    }

    [Test]
    public void Need_OnlyFreshRuns_ServeForReuseToo()
    {
        var need = DiskEstimate.Need([Named("ws", 12, fresh: true)], 0, 0, NoCap);

        Assert.That(need, Is.EqualTo(new DiskNeed(12 * Gb, 12 * Gb)));
    }

    [Test]
    public void Need_OnlyRunsInThePredictedWorkspace_Count()
    {
        var need = DiskEstimate.Need([Named("new", 3), Named("old", 90), EphemeralRun(80)], 0, 0, NoCap);

        Assert.That(need.ReuseBytes, Is.EqualTo(3 * Gb));
    }

    [Test]
    public void Need_Ephemeral_IsTheMostAnEphemeralRunTook()
    {
        var need = DiskEstimate.Need([EphemeralRun(4), EphemeralRun(9), Named("old", 90)], 0, 0, NoCap);

        Assert.That(need.FreshBytes, Is.EqualTo(9 * Gb));
    }

    [Test]
    public void Need_NoHistory_IsNothing()
    {
        Assert.That(DiskEstimate.Need([], 0, 0, NoCap), Is.EqualTo(DiskNeed.None));
        Assert.That(DiskEstimate.Need([new DiskRun(WorkspaceKind.Named, "ws", false, null, false, false, true)], 0, 0, NoCap), Is.EqualTo(DiskNeed.None), "unmeasured");
    }

    [Test]
    public void Need_IsCappedAtTheMostAnyWorkerCouldGive_SoAnOutlierCantBlockAScriptForGood()
    {
        var need = DiskEstimate.Need([Named("ws", 900), Named("ws", 10)], 0, 0, capBytes: 100 * Gb);

        Assert.That(need.ReuseBytes, Is.EqualTo(100 * Gb));
    }

    [Test]
    public void NeedsOnFleet_CapsAtTheMostRoomAnyWorkerCouldMake_AndKnowsTheWorkspacesSize()
    {
        IReadOnlyCollection<DispatchWorker> fleet = Fleet(Worker(20, ("ws", 40)), Worker(100), Worker(null, ("ws", 70)));

        var need = DiskEstimate.NeedsOnFleet([Named("ws", 900), Named("ws", 10)], null, 0, null, fleet).WithMirror;

        Assert.That(need.ReuseBytes, Is.EqualTo(95 * Gb), "100 free less the 5 kept free");
        Assert.That(need.FreshBytes, Is.EqualTo(95 * Gb));
        Assert.That(DiskEstimate.NeedsOnFleet([Named("ws", 3)], null, 0, null, fleet).WithMirror.FreshBytes, Is.EqualTo(73 * Gb), "the largest copy of the workspace anywhere, on top");
    }

    [Test]
    public void OtherRepositoriesMirrors_CountAsRoom_AndTheJobsOwnNever()
    {
        var worker = Worker(10, ("other", 5)) with { Mirrors = new Dictionary<string, long?> { ["own"] = 40 * Gb, ["old"] = 20 * Gb, ["unmeasured"] = null } };

        // 10 free + 5 + 20 - the floor of 5
        Assert.That(DiskEstimate.Fit(null, "own", new DiskNeed(0, 30 * Gb), worker), Is.Not.Null);
        Assert.That(DiskEstimate.Fit(null, "own", new DiskNeed(0, 31 * Gb), worker), Is.Null);
        Assert.That(DiskEstimate.Fit(null, "elsewhere", new DiskNeed(0, 70 * Gb), worker), Is.Not.Null, "to another repository's job, both are room");

        // Capped by what this very job could be given, or it would never run
        var need = DiskEstimate.NeedsOnFleet([EphemeralRun(900)], "own", 0, null, Fleet(worker)).WithMirror;
        Assert.That(need.FreshBytes, Is.EqualTo(30 * Gb));
        Assert.That(DiskEstimate.Fit(null, "own", need, worker), Is.Not.Null);
    }

    [Test]
    public void AWholeFetch_ComesOnTop_ButNotOfARunThatMayHaveIncludedOne()
    {
        var recent = DiskEstimate.Need([Named("ws", 3), Named("ws", 10, fresh: true)], 0, 20 * Gb, NoCap);
        Assert.That(recent, Is.EqualTo(new DiskNeed(23 * Gb, 30 * Gb)));

        var older = DiskEstimate.Need([Named("ws", 3) with { MayIncludeFetch = true }, Named("ws", 25, fresh: true) with { MayIncludeFetch = true }], 0, 20 * Gb, NoCap);
        Assert.That(older, Is.EqualTo(new DiskNeed(20 * Gb, 25 * Gb)), "at least the fetch, and the older figure as it stands");

        Assert.That(DiskEstimate.Need([], 0, 20 * Gb, NoCap), Is.EqualTo(new DiskNeed(20 * Gb, 20 * Gb)), "a script that has never run still fetches");
    }

    [TestCase(900, 20)]
    [TestCase(20, 900)]
    [TestCase(80, 80)]
    public void ACappedNeedWithAFetch_FitsTheRoomiestWorker_AndNotASmallerOne(long scriptGb, long mirrorGb)
    {
        var none = new Dictionary<string, long?>();
        var roomy = Worker(100) with { Mirrors = none };
        var small = Worker(60) with { Mirrors = none };

        var job = new DispatchJob(null, null, "own", DiskEstimate.NeedsOnFleet([EphemeralRun(scriptGb)], "own", mirrorGb * Gb, null, Fleet(roomy, small)));

        Assert.That(job.FitOn(roomy), Is.Not.Null);
        Assert.That(job.FitOn(small), Is.Null);
    }

    [Test]
    public void NeedsOnFleet_ACappedNeed_StillFitsSomewhere()
    {
        var holder = Worker(20, ("ws", 40), ("other", 30));
        var roomy = Worker(60);
        WorkerDisk[] fleet = [holder, roomy];

        var need = DiskEstimate.NeedsOnFleet([Named("ws", 900, stopped: true)], null, 0, null, Fleet(fleet)).WithMirror;

        Assert.That(fleet.Any(w => DiskEstimate.Fit("ws", null, need, w) != null), Is.True);
    }

    [Test]
    public void Fit_Reuses_WhenThereIsRoomForThat()
    {
        var fit = DiskEstimate.Fit("ws", null, new DiskNeed(10 * Gb, 60 * Gb), Worker(20, ("ws", 50)));

        Assert.That(fit, Is.EqualTo(new DiskFit(Reuses: true, StartFresh: false, NeededBytes: 10 * Gb, EvictBytes: 0, LeftoverBytes: 5 * Gb)));
    }

    [Test]
    public void Fit_DeletesOtherWorkspaces_WhenItMust()
    {
        var fit = DiskEstimate.Fit("ws", null, new DiskNeed(20 * Gb, 60 * Gb), Worker(10, ("ws", 50), ("other", 30)));

        Assert.That(fit!.Reuses, Is.True);
        Assert.That(fit.EvictBytes, Is.EqualTo(15 * Gb));
    }

    [Test]
    public void Fit_StartsFresh_WhenOnlyDeletingItsOwnCopyMakesRoom()
    {
        // The workspace has grown until reusing it leaves no room; starting over frees it all.
        var fit = DiskEstimate.Fit("ws", null, new DiskNeed(10 * Gb, 30 * Gb), Worker(6, ("ws", 50)));

        Assert.That(fit!.StartFresh, Is.True);
        Assert.That(fit.Reuses, Is.False);
        Assert.That(fit.NeededBytes, Is.EqualTo(30 * Gb));
        Assert.That(fit.EvictBytes, Is.Zero, "its own copy is enough");
    }

    [Test]
    public void Fit_NoRoomEvenAfterDeletingEverything_IsNull()
    {
        Assert.That(DiskEstimate.Fit("ws", null, new DiskNeed(80 * Gb, 90 * Gb), Worker(10, ("ws", 50), ("other", 20))), Is.Null);
    }

    [Test]
    public void Fit_UnmeasuredWorkspaces_CantBeCountedOn()
    {
        Assert.That(DiskEstimate.Fit(null, null, new DiskNeed(0, 20 * Gb), Worker(10, ("other", null))), Is.Null);
    }

    [Test]
    public void Gap_OfAHolder_IsOnTheCheaperWayIn_AndItsRoomLeavesOutItsOwnCopy()
    {
        // Reusing: 8 needed, 5 free less the floor of 5 = 0 to be had, 8 short. Afresh: 20 needed, 5 + 10 - 5 = 10 to be had, 10 short.
        var gap = DiskEstimate.Gap("ws", null, new DiskNeed(8 * Gb, 20 * Gb), Worker(5, ("ws", 10)));

        Assert.That(gap, Is.EqualTo(new DiskGap(NeededBytes: 8 * Gb, RoomBytes: 0)));
        Assert.That(gap!.ShortBytes, Is.EqualTo(8 * Gb));
    }

    [Test]
    public void Gap_OfAHolder_IsAfresh_WhenThatIsShorterOfRoom()
    {
        // Reusing: 30 needed, 10 - 5 = 5 to be had, 25 short. Afresh: 40 needed, 10 + 50 - 5 = 55 to be had: it would fit.
        var gap = DiskEstimate.Gap("ws", null, new DiskNeed(30 * Gb, 40 * Gb), Worker(10, ("ws", 50)));

        Assert.That(gap, Is.EqualTo(new DiskGap(NeededBytes: 40 * Gb, RoomBytes: 55 * Gb)));
    }

    [Test]
    public void Gap_OfAWorkerWithoutTheWorkspace_IsAfresh_CountingWhatDeletingTheOthersFrees()
    {
        var gap = DiskEstimate.Gap("ws", null, new DiskNeed(8 * Gb, 50 * Gb), Worker(10, ("other", 20), ("unmeasured", null)));

        Assert.That(gap, Is.EqualTo(new DiskGap(NeededBytes: 50 * Gb, RoomBytes: 25 * Gb)));
    }

    [Test]
    public void Gap_BelowTheFloor_IsShortEvenOfNothing()
    {
        var gap = DiskEstimate.Gap(null, null, DiskNeed.None, Worker(3));

        Assert.That(gap!.ShortBytes, Is.EqualTo(2 * Gb));
    }

    [Test]
    public void Gap_AgreesWithFit()
    {
        var cases = new[]
        {
            ("ws", new DiskNeed(8 * Gb, 20 * Gb), Worker(5, ("ws", 10))),
            ("ws", new DiskNeed(10 * Gb, 60 * Gb), Worker(20, ("ws", 50))),
            ("ws", new DiskNeed(10 * Gb, 30 * Gb), Worker(6, ("ws", 50))),
            ("ws", new DiskNeed(80 * Gb, 90 * Gb), Worker(10, ("ws", 50), ("other", 20))),
            ((string?)null, new DiskNeed(0, 20 * Gb), Worker(10, ("other", null))),
            ((string?)null, new DiskNeed(0, 20 * Gb), Worker(30, ("other", 10))),
        };
        Assert.Multiple(() =>
        {
            foreach (var (workspace, need, worker) in cases)
            {
                Assert.That(DiskEstimate.Gap(workspace, null, need, worker)!.ShortBytes <= 0, Is.EqualTo(DiskEstimate.Fit(workspace, null, need, worker) != null), $"{workspace} {need} {worker.Disk!.FreeBytes / Gb} GB free");
            }
        });
    }

    [Test]
    public void Gap_OfAWorkerNotYetHeardFrom_IsUnknown()
    {
        Assert.That(DiskEstimate.Gap("ws", null, new DiskNeed(8 * Gb, 20 * Gb), Worker(null)), Is.Null);
    }

    [Test]
    public void Fit_AWorkerNotYetHeardFrom_FitsAnything()
    {
        var fit = DiskEstimate.Fit("ws", null, new DiskNeed(900 * Gb, 900 * Gb), Worker(null, ("ws", null)));

        Assert.That(fit, Is.Not.Null);
        Assert.That(fit!.Reuses, Is.True);
    }
}
