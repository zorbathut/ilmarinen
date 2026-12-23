using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Ilmarinen.TrayClient;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>
/// The tray's client against the real REST API: reading a worker, and the round trip from a reading to a punt.
/// </summary>
[TestFixture]
[Category("Integration")]
public class TrayTests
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

    [Test]
    public async Task ReadWorker_ReadsEachState()
    {
        var idle = await DirectedWorker.ReadyAsync(_fixture, "tray-idle", "conn-tray-idle");
        var away = await DirectedWorker.ReadyAsync(_fixture, "tray-away", "conn-tray-away");
        await away.Hub.OnDisconnectedAsync(null);

        var idleReading = await Api.ReadWorkerAsync("tray-idle", CancellationToken.None);
        Assert.That(idleReading.Kind, Is.EqualTo(WorkerReadingKind.Found));
        Assert.That(idleReading.Status!.IsConnected, Is.True);
        Assert.That(idleReading.Runs, Is.Empty);

        var awayReading = await Api.ReadWorkerAsync("tray-away", CancellationToken.None);
        Assert.That(awayReading.Kind, Is.EqualTo(WorkerReadingKind.Found));
        Assert.That(awayReading.Status!.IsConnected, Is.False);

        Assert.That((await Api.ReadWorkerAsync("tray-nobody", CancellationToken.None)).Kind, Is.EqualTo(WorkerReadingKind.NoSuchWorker));
    }

    [Test]
    public async Task ARunTheTrayRead_IsPuntedByIt()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "tray-punt", "conn-tray-punt");
        var jobId = await StartAsync(worker);
        await DirectedWorker.ReadyAsync(_fixture, "tray-elsewhere", "conn-tray-elsewhere");

        var reading = await Api.ReadWorkerAsync("tray-punt", CancellationToken.None);
        var run = RunKey.Of(reading.Runs.Single());
        Assert.That(run.JobId, Is.EqualTo(jobId));
        var forecast = await Api.ForecastPuntAsync(jobId, CancellationToken.None);
        Assert.That(forecast!.Outcome, Is.EqualTo(PuntOutcome.GoesElsewhere));

        var answer = await Api.PuntAsync(run, force: false, CancellationToken.None);

        Assert.That(answer!.Status, Is.EqualTo(PuntStatus.Requested));
        var after = await Api.ReadWorkerAsync("tray-punt", CancellationToken.None);
        Assert.That(after.Runs.Single().PuntRequested, Is.True);
    }

    [Test]
    public async Task ARunWithNowhereElseToGo_IsRefused_ThenPuntedAnyway()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "tray-alone", "conn-tray-alone");
        await StartAsync(worker);
        var run = RunKey.Of((await Api.ReadWorkerAsync("tray-alone", CancellationToken.None)).Runs.Single());

        Assert.That((await Api.PuntAsync(run, force: false, CancellationToken.None))!.Status, Is.EqualTo(PuntStatus.WouldComeBack));
        Assert.That((await Api.PuntAsync(run, force: true, CancellationToken.None))!.Status, Is.EqualTo(PuntStatus.Requested));
    }

    private JobScheduler Scheduler
    {
        get
        {
            return _fixture.Services.GetRequiredService<JobScheduler>();
        }
    }

    private TrayApi Api
    {
        get
        {
            return new TrayApi(_fixture.HttpClient, _fixture.HttpClient.BaseAddress!);
        }
    }

    private static JobSubmission Submission()
    {
        return new JobSubmission { RepoUrl = "/nonexistent/repo", Ref = "master", ScriptPath = "pipeline.csx", Idempotent = true };
    }

    private async Task<Guid> StartAsync(DirectedWorker worker)
    {
        var jobId = await Scheduler.EnqueueJobAsync(Submission());
        var assignment = (await worker.SentAsync()).Assignments.Last(a => a.Id == jobId).AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        return jobId;
    }
}
