using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using System.Net.Http.Json;
using System.Net;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>
/// GET /api/workers/status: what one worker is doing, looked up by name.
/// </summary>
[TestFixture]
[Category("Integration")]
public class WorkerStatusTests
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
    public async Task Status_OfAWorkerRunningTwoJobs_ListsThem_EarliestStartedFirst()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "status-two", "conn-status-two");
        var later = await StartAsync(worker);
        // A worker runs one job at a time; two are Running for it only around a run the server has lost track of. This one was queued later but started earlier.
        var earlier = await Scheduler.EnqueueJobAsync(Submission());
        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
            await db.Jobs.Where(j => j.Id == earlier).ExecuteUpdateAsync(u => u
                .SetProperty(j => j.Status, JobStatus.Running)
                .SetProperty(j => j.WorkerId, worker.WorkerId)
                .SetProperty(j => j.StartedAt, DateTime.UtcNow.AddHours(-1)));
        }

        var status = await StatusAsync("status-two");

        Assert.That(status.Id, Is.EqualTo(worker.WorkerId));
        Assert.That(status.IsConnected, Is.True);
        Assert.That(status.RunningJobIds, Is.EqualTo(new[] { earlier, later }));
    }

    [Test]
    public async Task Status_SaysWhatHoldsTheWorker_AsItsModeJudgesIt()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "status-held", "conn-status-held");
        await worker.ReportAsync(worker.Idle() with { Hold = WorkerHold.InUse });
        Assert.That((await StatusAsync("status-held")).EffectiveHold, Is.EqualTo(WorkerHold.InUse));

        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.EvenWhileInUse);
        Assert.That((await StatusAsync("status-held")).EffectiveHold, Is.Null, "its mode waives that hold");

        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.Paused);
        Assert.That((await StatusAsync("status-held")).Mode, Is.EqualTo(WorkerMode.Paused));
    }

    [Test]
    public async Task Status_OfAnUnknownName_Is404()
    {
        var response = await _fixture.HttpClient.GetAsync("/api/workers/status?name=no-such-worker");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Status_FindsANameThatNeedsEscaping()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "status/with a slash", "conn-status-slash");

        Assert.That((await StatusAsync("status/with a slash")).Id, Is.EqualTo(worker.WorkerId));
    }

    private JobScheduler Scheduler
    {
        get
        {
            return _fixture.Services.GetRequiredService<JobScheduler>();
        }
    }

    private async Task<WorkerStatusInfo> StatusAsync(string name)
    {
        return (await _fixture.HttpClient.GetFromJsonAsync<WorkerStatusInfo>($"/api/workers/status?name={Uri.EscapeDataString(name)}"))!;
    }

    private static JobSubmission Submission()
    {
        return new JobSubmission { RepoUrl = "/nonexistent/repo", Ref = "master", ScriptPath = "pipeline.csx" };
    }

    private async Task<Guid> StartAsync(DirectedWorker worker)
    {
        var jobId = await Scheduler.EnqueueJobAsync(Submission());
        var assignment = (await worker.SentAsync()).Assignments.Last(a => a.Id == jobId).AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        return jobId;
    }
}
