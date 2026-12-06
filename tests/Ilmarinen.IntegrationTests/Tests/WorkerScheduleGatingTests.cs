using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.NotificationClient;
using Ilmarinen.Protocol;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Server.Services.Wake;
using Ilmarinen.Server.Services;
using Ilmarinen.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using System.Net.Http.Json;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>A worker's schedule: outside it the worker is sent no new jobs, as if paused; its jobs wait for it rather than count as stuck; and when it opens, what waits goes to it, waking it if it sleeps.</summary>
[TestFixture]
[Category("Integration")]
public class WorkerScheduleGatingTests
{
    private const string Zone = "Etc/UTC";
    private static readonly string[] DayNames = ["Su", "Mo", "Tu", "We", "Th", "Fr", "Sa"];

    private IntegrationTestFixture _fixture = null!;
    private ManualTime _time = null!;

    [SetUp]
    public async Task SetUp()
    {
        _time = new ManualTime();
        _fixture = new IntegrationTestFixture { ServerTime = _time };
        await _fixture.SetupAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _fixture.DisposeAsync();
    }

    private T Get<T>() where T : notnull
    {
        return _fixture.Services.GetRequiredService<T>();
    }

    private JobScheduler Scheduler
    {
        get { return Get<JobScheduler>(); }
    }

    /// <summary>A schedule open for <paramref name="length"/> from <paramref name="from"/> after now, to the minute, written for that day in UTC; the test's clock may be anywhere in the week and the day.</summary>
    private string Window(TimeSpan from, TimeSpan length)
    {
        var start = _time.GetUtcNow().UtcDateTime + from;
        start = new DateTime(start.Ticks - start.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        var end = start + length;
        return $"{DayNames[(int)start.DayOfWeek]} {start:HH:mm}-{end:HH:mm}";
    }

    /// <summary>Closed now, for another two hours, then open for two.</summary>
    private string OpensInTwoHours()
    {
        return Window(TimeSpan.FromHours(2), TimeSpan.FromHours(2));
    }

    /// <summary>Open now, for about another hour.</summary>
    private string ClosesInAnHour()
    {
        return Window(TimeSpan.FromHours(-1), TimeSpan.FromHours(2));
    }

    private static JobSubmission Submission(string minWorkerPriority = StandardPriority.Low)
    {
        return new JobSubmission
        {
            RepoUrl = "https://example.invalid/repo.git",
            Ref = "master",
            ScriptPath = "pipeline.csx",
            GitTokenMode = GitTokenMode.None,
            MinWorkerPriority = minWorkerPriority
        };
    }

    private async Task<DirectedWorker> ReadyWorkerAsync(string connectionId, string? schedule = null)
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, $"schedule-{connectionId}");
        await Get<WorkerRepository>().SetPriorityAsync(worker.WorkerId, await _fixture.PriorityIdAsync(PriorityKind.Worker, StandardPriority.Medium));
        if (schedule != null)
        {
            Assert.That(await Scheduler.SetWorkerScheduleAsync(worker.WorkerId, schedule, Zone), Is.True);
        }
        await worker.ConnectAsync(connectionId);
        await worker.ResumeAsync(worker.Idle());
        return worker;
    }

    private async Task<JobStatus> JobStatusAsync(Guid jobId)
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        return (await db.Jobs.FirstAsync(j => j.Id == jobId)).Status;
    }

    private async Task<UnsatisfiableJobsReport> StuckAsync()
    {
        using var client = new IlmarinenNotificationClient(_fixture.HttpClient.BaseAddress!.ToString(), _fixture.HttpClient);
        return await client.GetUnsatisfiableJobsAsync(CancellationToken.None);
    }

    private Task ScheduleTickAsync()
    {
        return Get<WorkerScheduleService>().TickAsync();
    }

    [Test]
    public async Task AWorkerOffSchedule_IsSentNoJob_UntilItsScheduleOpens()
    {
        var worker = await ReadyWorkerAsync("conn-closed", OpensInTwoHours());
        Assert.That(await worker.IsReadyAsync(), Is.False);

        var jobId = await Scheduler.EnqueueJobAsync(Submission());
        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Queued));
        Assert.That((await worker.SentAsync()).Assignments, Is.Empty);

        _time.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        await ScheduleTickAsync();

        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Running), "the tick dispatches; nothing else would");
        Assert.That((await worker.SentAsync()).Assignments.Select(a => a.Id), Is.EqualTo(new[] { jobId }));
    }

    [Test]
    public async Task AWorkerInsideItsSchedule_TakesJobs()
    {
        var worker = await ReadyWorkerAsync("conn-open", ClosesInAnHour());

        var jobId = await Scheduler.EnqueueJobAsync(Submission());

        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Running));
        Assert.That((await worker.SentAsync()).Assignments.Select(a => a.Id), Is.EqualTo(new[] { jobId }));
    }

    [Test]
    public async Task AScheduleClosingMidJob_LetsItFinish_ButTheWorkerTakesNoNextJob()
    {
        var worker = await ReadyWorkerAsync("conn-closing", ClosesInAnHour());
        var first = await Scheduler.EnqueueJobAsync(Submission());
        var assignment = (await worker.SentAsync()).Assignments.Single();
        await worker.ReportAsync(worker.Running(first, assignment.AssignmentId));

        _time.Advance(TimeSpan.FromHours(2));
        await ScheduleTickAsync();
        var second = await Scheduler.EnqueueJobAsync(Submission());
        await worker.ReportAsync(DirectedWorker.Completed(first, assignment.AssignmentId, JobStatus.Success));
        await worker.ReportAsync(worker.Idle());

        Assert.That(await JobStatusAsync(first), Is.EqualTo(JobStatus.Success), "a schedule stops new work, not the job in hand");
        Assert.That(await JobStatusAsync(second), Is.EqualTo(JobStatus.Queued));
        Assert.That((await worker.SentAsync()).Assignments, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task APausedWorker_StaysPaused_InsideItsSchedule()
    {
        var worker = await ReadyWorkerAsync("conn-paused-open", ClosesInAnHour());
        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.Paused);

        var jobId = await Scheduler.EnqueueJobAsync(Submission());
        await ScheduleTickAsync();

        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Queued));
        Assert.That(await worker.IsReadyAsync(), Is.False);
    }

    [Test]
    public async Task JobsWaitingForAClosedSchedule_AreNotStuck_AndAreForecastFromItsOpening()
    {
        await ReadyWorkerAsync("conn-waiting", OpensInTwoHours());
        await Scheduler.EnqueueJobAsync(Submission());

        var report = await StuckAsync();
        Assert.That(report.Jobs, Is.Empty);
        Assert.That(report.HighestAvailableWorkerPriority?.Name, Is.EqualTo(StandardPriority.Medium));

        var estimate = await _fixture.HttpClient.GetFromJsonAsync<QueueEstimate>("/api/jobs/queue/estimate");
        Assert.That(estimate!.UnsatisfiableJobs, Is.Zero);
        Assert.That(estimate.AvailableWorkers, Is.Zero);
        Assert.That(estimate.EstimatedDrainSeconds, Is.GreaterThan(TimeSpan.FromHours(1).TotalSeconds), "not before the schedule opens");
    }

    [Test]
    public async Task JobsBehindAPausedWorkerOffSchedule_AreStuck_AndNameItAsPaused()
    {
        var worker = await ReadyWorkerAsync("conn-waiting-paused", OpensInTwoHours());
        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.Paused);
        var jobId = await Scheduler.EnqueueJobAsync(Submission());

        var report = await StuckAsync();

        Assert.That(report.Jobs.Select(j => j.Id), Is.EqualTo(new[] { jobId }));
        Assert.That(report.PausedWorkers, Is.EqualTo(new[] { "schedule-conn-waiting-paused" }));
    }

    [Test]
    public async Task JobsBehindAScheduleThatNeverOpens_AreStuck()
    {
        await ReadyWorkerAsync("conn-never", "Mo-Su off");
        var jobId = await Scheduler.EnqueueJobAsync(Submission());

        var report = await StuckAsync();

        Assert.That(report.Jobs.Select(j => j.Id), Is.EqualTo(new[] { jobId }));
        Assert.That(report.PausedWorkers, Is.Empty);
    }

    [Test]
    public async Task ASleeperOffSchedule_IsNotWoken_UntilItsScheduleOpens_AndItsJobsAreNotStuckMeanwhile()
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, "schedule-sleeper");
        await Get<WorkerRepository>().SetWakeMacAddressAsync(worker.WorkerId, "aa:bb:cc:dd:ee:51");
        Assert.That(await Scheduler.SetWorkerScheduleAsync(worker.WorkerId, OpensInTwoHours(), Zone), Is.True);
        await Scheduler.EnqueueJobAsync(Submission());
        _time.Advance(TimeSpan.FromMinutes(2));

        await Get<WorkerWaker>().TickAsync(CancellationToken.None);
        Assert.That(Get<RecordingWakeSender>().Sent, Is.Empty);
        Assert.That((await StuckAsync()).Jobs, Is.Empty, "waiting for the schedule, not stuck");

        _time.Advance(TimeSpan.FromHours(2));
        await Get<WorkerWaker>().TickAsync(CancellationToken.None);
        Assert.That(Get<RecordingWakeSender>().Sent, Is.EqualTo(new[] { "aa:bb:cc:dd:ee:51" }));
    }

    [Test]
    public async Task TheViews_SayWhenAWorkerIsOffSchedule()
    {
        var worker = await ReadyWorkerAsync("conn-views", OpensInTwoHours());

        var view = await Get<WorkerRepository>().GetByIdAsync(worker.WorkerId);
        Assert.That(view!.OffSchedule, Is.True);
        Assert.That(view.ScheduleTimeZone, Is.EqualTo(Zone));
        Assert.That(view.ScheduleError, Is.Null);
        var status = await _fixture.HttpClient.GetFromJsonAsync<WorkerStatusInfo>("/api/workers/status?name=schedule-conn-views");
        Assert.That(status!.OffSchedule, Is.True);

        _time.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        Assert.That((await Get<WorkerRepository>().GetByIdAsync(worker.WorkerId))!.OffSchedule, Is.False);
    }

    [Test]
    public async Task AnInvalidSchedule_IsRefused_AndStoresNothing()
    {
        var worker = await ReadyWorkerAsync("conn-invalid", ClosesInAnHour());

        Assert.ThrowsAsync<InvalidSubmissionException>(() => Scheduler.SetWorkerScheduleAsync(worker.WorkerId, "Mon 10:00-12:00", Zone));
        Assert.ThrowsAsync<InvalidSubmissionException>(() => Scheduler.SetWorkerScheduleAsync(worker.WorkerId, "Mo 10:00-12:00", "Mars/Olympus_Mons"));

        var view = await Get<WorkerRepository>().GetByIdAsync(worker.WorkerId);
        Assert.That(view!.Schedule, Is.Not.Null.And.Not.EqualTo("Mon 10:00-12:00"));
        Assert.That(view.ScheduleTimeZone, Is.EqualTo(Zone));
    }

    [Test]
    public async Task ClearingTheSchedule_LetsTheWorkerTakeJobsAtOnce()
    {
        var worker = await ReadyWorkerAsync("conn-clear", OpensInTwoHours());
        var jobId = await Scheduler.EnqueueJobAsync(Submission());

        Assert.That(await Scheduler.SetWorkerScheduleAsync(worker.WorkerId, "  ", null), Is.True);

        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Running), "clearing dispatches");
        var view = await Get<WorkerRepository>().GetByIdAsync(worker.WorkerId);
        Assert.That(view!.Schedule, Is.Null);
        Assert.That(view.ScheduleTimeZone, Is.Null);
    }

    // As if its zone had left tzdata since it was saved: nothing the server accepts now could store it.
    [Test]
    public async Task AStoredScheduleThatCantBeRead_HoldsTheWorker_SaysWhy_AndItsJobsAreStuck()
    {
        var worker = await ReadyWorkerAsync("conn-unreadable", ClosesInAnHour());
        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
            await db.Workers.Where(w => w.Id == worker.WorkerId).ExecuteUpdateAsync(s => s.SetProperty(w => w.ScheduleTimeZone, "Mars/Olympus_Mons"));
        }

        var jobId = await Scheduler.EnqueueJobAsync(Submission());

        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Queued));
        Assert.That(await worker.IsReadyAsync(), Is.False);
        var view = await Get<WorkerRepository>().GetByIdAsync(worker.WorkerId);
        Assert.That(view!.OffSchedule, Is.True);
        Assert.That(view.ScheduleError, Is.Not.Null.And.Not.Empty);
        Assert.That((await StuckAsync()).Jobs.Select(j => j.Id), Is.EqualTo(new[] { jobId }), "it will never open by itself");
    }

    [Test]
    public async Task SettingTheScheduleOfAnUnknownWorker_Fails()
    {
        Assert.That(await Scheduler.SetWorkerScheduleAsync(Guid.NewGuid(), "Mo 10:00-12:00", Zone), Is.False);
    }

    [Test]
    public async Task ASchedule_SurvivesAServerRestart()
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, "schedule-restart");
        var schedule = OpensInTwoHours();
        await Scheduler.SetWorkerScheduleAsync(worker.WorkerId, schedule, Zone);

        await _fixture.RestartServerAsync(null);

        var jobId = await Scheduler.EnqueueJobAsync(Submission());
        await worker.ConnectAsync("conn-schedule-restart");
        await worker.ResumeAsync(worker.Idle());

        Assert.That(await JobStatusAsync(jobId), Is.EqualTo(JobStatus.Queued));
        var view = await Get<WorkerRepository>().GetByIdAsync(worker.WorkerId);
        Assert.That(view!.Schedule, Is.EqualTo(schedule));
        Assert.That(view.OffSchedule, Is.True);
    }
}
