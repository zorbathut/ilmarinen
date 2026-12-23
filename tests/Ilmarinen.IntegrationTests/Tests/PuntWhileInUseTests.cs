using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>A worker in <see cref="WorkerMode.PuntWhileInUse"/>: the server punts the job it runs as soon as someone is using its machine, and in no other mode.</summary>
[TestFixture]
[Category("Integration")]
public class PuntWhileInUseTests
{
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

    private static JobSubmission Submission()
    {
        return new JobSubmission
        {
            Idempotent = true,
            RepoUrl = "https://example.invalid/repo.git",
            Ref = "master",
            ScriptPath = "pipeline.csx",
            GitTokenMode = GitTokenMode.None
        };
    }

    private async Task<(DirectedWorker Worker, Guid JobId, Guid AssignmentId)> RunningAsync(string name, WorkerMode mode)
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, name, $"conn-{name}");
        var jobId = await Scheduler.EnqueueJobAsync(Submission());
        var assignment = (await worker.SentAsync()).Assignments.Single(a => a.Id == jobId).AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        // Once the job runs, so a mode that takes no new jobs (Paused) still has one to keep or give up.
        Assert.That(await Scheduler.SetWorkerModeAsync(worker.WorkerId, mode), Is.True);
        return (worker, jobId, assignment);
    }

    private static WorkerState InUse(WorkerState state)
    {
        return state with { Hold = WorkerHold.InUse };
    }

    private async Task<IReadOnlyList<string>> ServerLinesAsync(Guid jobId)
    {
        await _fixture.Services.GetRequiredService<LogStreamService>().FlushJobAsync(jobId);
        using var scope = _fixture.Services.CreateScope();
        var chunks = await scope.ServiceProvider.GetRequiredService<JobLogRepository>().GetChunksAsync(jobId, 0, 1000);
        var seen = new HashSet<int>();
        return chunks.Where(c => seen.Add(c.SequenceNumber)).Select(c => c.Content).Where(c => c.Contains("[ilmarinen]")).ToList();
    }

    [Test]
    public async Task InUse_PuntsTheRunningJob_WhichGoesBackInTheQueue_NotToTheHeldWorker()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt", WorkerMode.PuntWhileInUse);

        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));

        Assert.That((await worker.SentAsync()).CancelledJobs, Is.EqualTo(new[] { jobId.ToString() }));
        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.True);
        Assert.That(await ServerLinesAsync(jobId), Has.Count.EqualTo(1), "the punt's line");

        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled));
        await worker.ReportAsync(InUse(worker.Idle()));

        Assert.That((await _fixture.GetJobAsync(jobId)).Status, Is.EqualTo(JobStatus.Queued));
        Assert.That((await worker.SentAsync()).Assignments, Has.Count.EqualTo(1), "held while in use, so not handed it back");
    }

    [Test]
    public async Task InUse_InAnyOtherMode_PuntsNothing()
    {
        foreach (var mode in Enum.GetValues<WorkerMode>().Where(m => m != WorkerMode.PuntWhileInUse))
        {
            var (worker, jobId, assignment) = await RunningAsync($"no-autopunt-{mode}", mode);

            await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));

            Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty, mode.ToString());
            Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.False, mode.ToString());
        }
    }

    [Test]
    public async Task SwitchingToTheMode_WhileInUse_PuntsAtOnce()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-switch", WorkerMode.Normal);
        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));
        Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty);

        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.PuntWhileInUse);

        Assert.That((await worker.SentAsync()).CancelledJobs, Is.EqualTo(new[] { jobId.ToString() }));
        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.True);
        Assert.That(await ServerLinesAsync(jobId), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task SwitchingAwayFromTheMode_WhileInUse_PuntsNothing()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-switch-away", WorkerMode.Normal);
        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));

        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.EvenWhileInUse);
        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.Normal);

        Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty);
    }

    // The operator's choice: the machine is freed even when no other worker can take the job, which waits, and comes back here once whoever was at the machine has left.
    [Test]
    public async Task WithNowhereElseToGo_TheJobWaits_AndComesBackOnceTheMachineIsFree()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-alone", WorkerMode.PuntWhileInUse);
        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));
        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled));
        await worker.ReportAsync(InUse(worker.Idle()));
        Assert.That((await _fixture.GetJobAsync(jobId)).Status, Is.EqualTo(JobStatus.Queued));

        await worker.ReportAsync(worker.Idle());

        var assignments = (await worker.SentAsync()).Assignments.Where(a => a.Id == jobId).ToList();
        Assert.That(assignments, Has.Count.EqualTo(2));
        Assert.That(assignments[1].AssignmentId, Is.Not.EqualTo(assignment), "a new run, from scratch");
    }

    [Test]
    public async Task WithAnotherWorkerReady_TheJobGoesThere()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-away", WorkerMode.PuntWhileInUse);
        var other = await DirectedWorker.ReadyAsync(_fixture, "autopunt-other", "conn-autopunt-other");

        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));
        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled));

        Assert.That((await other.SentAsync()).Assignments.Select(a => a.Id), Is.EqualTo(new[] { jobId }));
    }

    // Outside its schedule a worker takes no new jobs, but what it runs is still given up for whoever is at the machine.
    [Test]
    public async Task OffSchedule_StillPunts()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-off-schedule", WorkerMode.PuntWhileInUse);
        Assert.That(await Scheduler.SetWorkerScheduleAsync(worker.WorkerId, "Mo-Su off", "Etc/UTC"), Is.True);

        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));

        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.True);
    }

    // Stopped by the Resume answer itself, not by a cancel racing it.
    [Test]
    public async Task AResumeInUseWhileRunning_PuntsTheJob_ThroughItsAnswer()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-resume", WorkerMode.PuntWhileInUse);

        await worker.ConnectAsync("conn-autopunt-resume-2");
        var response = await worker.ResumeAsync(InUse(worker.Running(jobId, assignment)));

        Assert.That(response.Answer, Is.EqualTo(SessionAnswer.Ok));
        Assert.That(response.AbortAssignments, Is.EqualTo(new[] { assignment }));
        Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty);
        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.True);
        Assert.That(await ServerLinesAsync(jobId), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AResumeWithThePuntPending_StopsTheRunAgain_WithoutPuntingTwice()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-resume-pending", WorkerMode.PuntWhileInUse);
        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));

        await worker.ConnectAsync("conn-autopunt-resume-pending-2");
        var response = await worker.ResumeAsync(InUse(worker.Running(jobId, assignment)));

        Assert.That(response.AbortAssignments, Is.EqualTo(new[] { assignment }));
        Assert.That(await ServerLinesAsync(jobId), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RepeatedReportsWhileInUse_PuntOnce()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-repeat", WorkerMode.PuntWhileInUse);

        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));
        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));
        await worker.ReportAsync(InUse(worker.Running(jobId, assignment)));

        Assert.That((await worker.SentAsync()).CancelledJobs, Has.Count.EqualTo(1));
        Assert.That(await ServerLinesAsync(jobId), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task OtherHolds_PuntNothing()
    {
        var (worker, jobId, assignment) = await RunningAsync("autopunt-sleeping", WorkerMode.PuntWhileInUse);

        await worker.ReportAsync(worker.Running(jobId, assignment) with { Hold = WorkerHold.Sleeping });

        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.False);
    }
}
