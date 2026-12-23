using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>A job whose worker stopped it for disk: queued again, for a worker that hasn't stopped it if there is one, until it has been stopped too often.</summary>
[TestFixture]
[Category("Integration")]
public class DiskStopTests
{
    private const long Gb = FakeDiskSpace.Gb;

    private IntegrationTestFixture _fixture = null!;

    [SetUp]
    public async Task SetUp()
    {
        _fixture = new IntegrationTestFixture();
        await _fixture.SetupAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _fixture.DisposeAsync();
    }

    private JobScheduler Scheduler
    {
        get { return _fixture.Services.GetRequiredService<JobScheduler>(); }
    }

    private Task<Guid> EnqueueAsync(string script = "a.csx", bool idempotent = true)
    {
        return Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = "https://example.com/repo", Ref = "main", ScriptPath = script, Idempotent = idempotent });
    }

    private async Task<DirectedWorker> WorkerAsync(string name, long freeGb = 400, string priority = StandardPriority.Medium)
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, name);
        await Scheduler.SetWorkerPriorityAsync(worker.WorkerId, await _fixture.PriorityIdAsync(PriorityKind.Worker, priority));
        await worker.ConnectAsync($"conn-{name}");
        await worker.ResumeAsync(worker.Idle());
        await worker.Hub.ReportDiskSpace(new DiskSpaceReport { FreeBytes = freeGb * Gb, TotalBytes = 1000 * Gb });
        return worker;
    }

    private static JobDiskUse Stop(long usedGb, WorkspaceKind kind = WorkspaceKind.Ephemeral, string? workspace = null, bool fresh = false)
    {
        return new JobDiskUse { WorkspaceKind = kind, WorkspaceName = workspace, WorkspaceFresh = fresh, UsedBytes = usedGb * Gb, StoppedForDisk = true, FetchedBytes = 0, StoppedInFetch = false };
    }

    /// <summary>The assignment the worker was last sent for the job.</summary>
    private static async Task<JobAssignment> AssignedAsync(DirectedWorker worker, Guid jobId)
    {
        return (await worker.SentAsync()).Assignments.Last(a => a.Id == jobId);
    }

    private async Task<JobAssignment> StartAsync(DirectedWorker worker, Guid jobId)
    {
        var assignment = await AssignedAsync(worker, jobId);
        await worker.ReportAsync(worker.Running(jobId, assignment.AssignmentId));
        return assignment;
    }

    /// <summary>The worker runs the job it was sent, stops it for disk, and goes idle.</summary>
    private async Task<JobAssignment> StopAsync(DirectedWorker worker, Guid jobId, JobDiskUse stop)
    {
        var assignment = await StartAsync(worker, jobId);
        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment.AssignmentId, JobStatus.Failed) with { DiskUse = stop });
        await worker.ReportAsync(worker.Idle());
        return assignment;
    }

    private async Task<(JobStatus Status, Guid? WorkerId)> JobAsync(Guid jobId)
    {
        var job = await _fixture.GetJobAsync(jobId);
        return (job.Status, job.WorkerId);
    }

    private async Task<int> NotificationsAsync(Guid jobId)
    {
        using var scope = _fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>().Notifications.CountAsync(n => n.JobId == jobId);
    }

    [Test]
    public async Task WithNoOtherWorker_ItGoesBack_AskingForTwiceWhatItUsed_AndTheThirdStopFailsIt()
    {
        await _fixture.RegisterSubscriberAsync(new SubscriberRegistration { Name = "listener" });
        var worker = await WorkerAsync("only");
        var jobId = await EnqueueAsync();
        var created = (await _fixture.GetJobAsync(jobId)).CreatedAt;

        var first = await StopAsync(worker, jobId, Stop(20));
        Assert.That(first.DiskNeededBytes, Is.Zero);
        var second = await StopAsync(worker, jobId, Stop(45));
        Assert.That(second.DiskNeededBytes, Is.EqualTo(40 * Gb));
        Assert.That(await NotificationsAsync(jobId), Is.Zero, "it hasn't ended");
        Assert.That((await _fixture.GetJobAsync(jobId)).CreatedAt, Is.EqualTo(created), "its place in the queue");
        var third = await StopAsync(worker, jobId, Stop(100));
        Assert.That(third.DiskNeededBytes, Is.EqualTo(90 * Gb));

        var job = await _fixture.GetJobAsync(jobId);
        Assert.That((job.Status, job.DiskUse!.StoppedForDisk), Is.EqualTo((JobStatus.Failed, true)));
        Assert.That(await NotificationsAsync(jobId), Is.EqualTo(1));
        Assert.That((await worker.SentAsync()).Assignments, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task ItGoesToAnotherWorker_WaitingForOneThatIsBusy_ThoughOfLowerPriority()
    {
        var full = await WorkerAsync("full", priority: StandardPriority.High);
        var jobId = await EnqueueAsync();
        await StartAsync(full, jobId);
        var other = await WorkerAsync("other", priority: StandardPriority.Low);
        var busyWith = await EnqueueAsync("b.csx");
        var busy = await StartAsync(other, busyWith);

        await StopAsync(full, jobId, Stop(20));

        Assert.That(await JobAsync(jobId), Is.EqualTo((JobStatus.Queued, (Guid?)null)), "not back to the one that is free");
        await other.ReportAsync(DirectedWorker.Completed(busyWith, busy.AssignmentId, JobStatus.Success));
        await other.ReportAsync(other.Idle());
        Assert.That(await JobAsync(jobId), Is.EqualTo((JobStatus.Running, (Guid?)other.WorkerId)));
    }

    [Test]
    public async Task ItGoesBack_WhenTheOtherWorkerHasNoRoom()
    {
        var full = await WorkerAsync("roomy");
        var jobId = await EnqueueAsync();
        await StartAsync(full, jobId);
        await WorkerAsync("small", freeGb: 30);

        await StopAsync(full, jobId, Stop(20));

        Assert.That(await JobAsync(jobId), Is.EqualTo((JobStatus.Running, (Guid?)full.WorkerId)), "twice 20 doesn't fit the other's 30");
    }

    [Test]
    public async Task ItGoesBack_OnceTheWorkerItWaitedForIsGone_WithinATick()
    {
        var full = await WorkerAsync("stopper");
        var jobId = await EnqueueAsync();
        await StartAsync(full, jobId);
        var other = await WorkerAsync("leaver");
        await StartAsync(other, await EnqueueAsync("b.csx"));
        var ticker = _fixture.Services.GetRequiredService<WorkerScheduleService>();
        await ticker.TickAsync();
        await StopAsync(full, jobId, Stop(20));
        await ticker.TickAsync();
        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Queued));

        await Scheduler.SetWorkerModeAsync(other.WorkerId, WorkerMode.Paused);
        await ticker.TickAsync();

        Assert.That(await JobAsync(jobId), Is.EqualTo((JobStatus.Running, (Guid?)full.WorkerId)));
    }

    [Test]
    public async Task AnOutcomeDeliveredAgain_ChangesNothingMore()
    {
        var worker = await WorkerAsync("repeater");
        var jobId = await EnqueueAsync();
        var first = await StopAsync(worker, jobId, Stop(20));
        var second = await StartAsync(worker, jobId);

        await worker.ReportAsync(DirectedWorker.Completed(jobId, first.AssignmentId, JobStatus.Failed) with { DiskUse = Stop(20) });

        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Running));
        Assert.That((await AssignedAsync(worker, jobId)).AssignmentId, Is.EqualTo(second.AssignmentId));
        Assert.That((await StopsAsync(jobId)), Is.EqualTo(1));
    }

    [Test]
    public async Task AStopRecordedBeforeTheServerWentDown_StillQueuesTheJob_WhenDeliveredAgain()
    {
        var worker = await WorkerAsync("crash");
        var jobId = await EnqueueAsync();
        var assignment = await StartAsync(worker, jobId);
        var outcome = DirectedWorker.Completed(jobId, assignment.AssignmentId, JobStatus.Failed) with { DiskUse = Stop(20) };
        using (var scope = _fixture.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RunHistoryRepository>().SaveRunAsync(worker.WorkerId, outcome, JobStatus.Failed, punted: false);
        }

        await worker.ReportAsync(outcome);

        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Queued));
        Assert.That(await StopsAsync(jobId), Is.EqualTo(1));
    }

    [Test]
    public async Task ACancelledJob_IsNotQueuedAgain()
    {
        var worker = await WorkerAsync("cancelled");
        var jobId = await EnqueueAsync();
        await StartAsync(worker, jobId);
        await Scheduler.CancelJobAsync(jobId, "from a test");

        await StopAsync(worker, jobId, Stop(20));

        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Failed), "a real outcome overrides a cancel, as ever");
        Assert.That((await worker.SentAsync()).Assignments, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task APunt_QueuesTheJobEvenAfterItsLastTry_AndTheNextStopFailsIt()
    {
        var worker = await WorkerAsync("punted");
        var jobId = await EnqueueAsync();
        await StopAsync(worker, jobId, Stop(1));
        await StopAsync(worker, jobId, Stop(1));
        await StartAsync(worker, jobId);
        var started = (await _fixture.GetJobAsync(jobId)).StartedAt!.Value;
        Assert.That((await Scheduler.PuntJobAsync(jobId, started, force: true, "from a test"))!.Status, Is.EqualTo(PuntStatus.Requested));

        await StopAsync(worker, jobId, Stop(1));
        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Running), "a fourth run");

        await StopAsync(worker, jobId, Stop(1));
        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Failed));
    }

    [Test]
    public async Task AStopThatSaysNothing_StillCounts()
    {
        var worker = await WorkerAsync("silent");
        var jobId = await EnqueueAsync();

        await StopAsync(worker, jobId, Stop(0, WorkspaceKind.Unknown));
        await StopAsync(worker, jobId, Stop(0));
        await StopAsync(worker, jobId, Stop(0, WorkspaceKind.Unknown));

        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Failed));
    }

    [Test]
    public async Task AJobNotMarkedIdempotent_FailsAtItsFirstStop()
    {
        var worker = await WorkerAsync("once");
        var jobId = await EnqueueAsync(idempotent: false);

        await StopAsync(worker, jobId, Stop(20));

        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(JobStatus.Failed));
        Assert.That((await worker.SentAsync()).Assignments, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnotherJobOfTheScript_LearnsFromTheStop_WhichCountsOnce_AlsoIfTheJobIsThenCancelled()
    {
        var full = await WorkerAsync("teacher");
        var jobId = await EnqueueAsync();
        await StopAsync(full, jobId, Stop(20));
        await StopAsync(full, jobId, Stop(30));

        var once = new[] { ((long?)(30 * Gb), true) };
        Assert.That((await HistoryAsync()).Select(r => (r.UsedBytes, r.StoppedForDisk)), Is.EqualTo(once));
        await Scheduler.CancelJobAsync(jobId, "from a test");
        Assert.That((await HistoryAsync()).Select(r => (r.UsedBytes, r.StoppedForDisk)), Is.EqualTo(once));
    }

    [Test]
    public async Task AStopReusingAWorkspace_IsStillKnown_AfterABiggerOneMakingItAfresh()
    {
        var worker = await WorkerAsync("both-ways");
        var jobId = await EnqueueAsync();
        await StopAsync(worker, jobId, Stop(30, WorkspaceKind.Named, "ws"));
        await StopAsync(worker, jobId, Stop(50, WorkspaceKind.Named, "ws", fresh: true));

        Assert.That(DiskEstimate.Need(await HistoryAsync(), 0, 0, long.MaxValue), Is.EqualTo(new DiskNeed(60 * Gb, 100 * Gb)));
    }

    private async Task<IReadOnlyList<DiskRun>> HistoryAsync()
    {
        using var scope = _fixture.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<JobRepository>().GetDiskHistoryAsync([("https://example.com/repo", "a.csx")])).Single().Value;
    }

    [Test]
    public void AStopMakingAWorkspaceAfresh_DoesntRaiseWhatReusingItNeeds()
    {
        var need = DiskEstimate.Need(
        [
            new DiskRun(WorkspaceKind.Named, "ws", Fresh: true, 60 * Gb, StoppedForDisk: true, MayIncludeFetch: false, Succeeded: false),
            new DiskRun(WorkspaceKind.Named, "ws", Fresh: false, 1 * Gb, StoppedForDisk: false, MayIncludeFetch: false, Succeeded: true)
        ], 0, 0, long.MaxValue);

        Assert.That(need, Is.EqualTo(new DiskNeed(1 * Gb, 120 * Gb)));
    }

    private async Task<int> StopsAsync(Guid jobId)
    {
        using var scope = _fixture.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<JobRepository>().GetDiskStopsAsync([jobId])).Count;
    }
}
