using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using System.Net.Http.Json;
using System.Net;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>Changing whether a job is idempotent after it was submitted: until when, and that what stops runs goes by the mark as it is then.</summary>
[TestFixture]
[Category("Integration")]
public class IdempotentChangeTests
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

    private Task<Guid> EnqueueAsync(bool idempotent)
    {
        return Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = "https://example.com/repo", Ref = "main", ScriptPath = "a.csx", Idempotent = idempotent });
    }

    private async Task<(DirectedWorker Worker, Guid JobId, Guid Assignment)> RunningAsync(bool idempotent, WorkerMode mode = WorkerMode.Normal)
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "marker", "conn-marker");
        await Scheduler.SetWorkerModeAsync(worker.WorkerId, mode);
        var jobId = await EnqueueAsync(idempotent);
        var assignment = (await worker.SentAsync()).Assignments.Single().AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        return (worker, jobId, assignment);
    }

    private async Task<HttpStatusCode> PutAsync(Guid jobId, JobUpdate update)
    {
        return (await _fixture.HttpClient.PutAsJsonAsync($"/api/jobs/{jobId}", update)).StatusCode;
    }

    private Task<HttpStatusCode> MarkAsync(Guid jobId, bool idempotent)
    {
        return PutAsync(jobId, new JobUpdate { Idempotent = idempotent });
    }

    private async Task<(JobStatus Status, bool Idempotent)> JobAsync(Guid jobId)
    {
        var job = await _fixture.GetJobAsync(jobId);
        return (job.Status, job.Idempotent);
    }

    /// <summary>The server's lines in the job's log.</summary>
    private async Task<int> LinesAsync(Guid jobId)
    {
        return (await _fixture.GetJobLogsAsync(jobId)).Split("[ilmarinen]").Length - 1;
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AQueuedJob_CanBeMarkedAndUnmarked_LeavingItsPriorities(bool to)
    {
        var jobId = await EnqueueAsync(!to);
        var before = await _fixture.GetJobAsync(jobId);

        Assert.That(await MarkAsync(jobId, to), Is.EqualTo(HttpStatusCode.OK));

        var job = await _fixture.GetJobAsync(jobId);
        Assert.That((job.Idempotent, job.Priority, job.MinWorkerPriority), Is.EqualTo((to, before.Priority, before.MinWorkerPriority)));
        Assert.That(await LinesAsync(jobId), Is.EqualTo(1));

        Assert.That(await MarkAsync(jobId, to), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await LinesAsync(jobId), Is.EqualTo(1), "nothing changed the second time");

        Assert.That(await PutAsync(jobId, new JobUpdate { Priority = StandardPriority.High }), Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await JobAsync(jobId)).Idempotent, Is.EqualTo(to), "a change of something else");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARunningJob_CanBeMarkedAndUnmarked_ButNotWithAPriority(bool to)
    {
        var (worker, jobId, _) = await RunningAsync(!to);

        Assert.That(await PutAsync(jobId, new JobUpdate { Idempotent = to, Priority = StandardPriority.High }), Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await JobAsync(jobId), await LinesAsync(jobId)), Is.EqualTo(((JobStatus.Running, !to), 0)), "all or nothing");

        Assert.That(await MarkAsync(jobId, to), Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await JobAsync(jobId), await LinesAsync(jobId)), Is.EqualTo(((JobStatus.Running, to), 1)));
        Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty);
    }

    [Test]
    public async Task AQueuedJob_CanBeMarkedAndGivenPrioritiesAtOnce_WhichDispatches()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "any", "conn-any");
        await Scheduler.SetWorkerPriorityAsync(worker.WorkerId, await _fixture.PriorityIdAsync(PriorityKind.Worker, StandardPriority.Low));
        var jobId = await Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = "https://example.com/repo", Ref = "main", ScriptPath = "a.csx", MinWorkerPriority = StandardPriority.High });
        Assert.That((await worker.SentAsync()).Assignments, Is.Empty);

        Assert.That(await PutAsync(jobId, new JobUpdate { Idempotent = true, Priority = "test-unknown" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await JobAsync(jobId), await LinesAsync(jobId)), Is.EqualTo(((JobStatus.Queued, false), 0)));

        Assert.That(await PutAsync(jobId, new JobUpdate { Idempotent = true, Priority = StandardPriority.High, MinWorkerPriority = PriorityNames.AnyWorker }), Is.EqualTo(HttpStatusCode.OK));

        var job = await _fixture.GetJobAsync(jobId);
        Assert.That((job.Idempotent, job.Priority.Name, job.MinWorkerPriority), Is.EqualTo((true, StandardPriority.High, (PriorityRef?)null)));
        Assert.That((await worker.SentAsync()).Assignments.Select(a => a.Id), Is.EqualTo(new[] { jobId }));
    }

    [Test]
    public async Task AFinishedJob_KeepsItsMark()
    {
        var (worker, jobId, assignment) = await RunningAsync(idempotent: false);
        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Success));

        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await MarkAsync(jobId, false), Is.EqualTo(HttpStatusCode.Conflict), "even to what it is");

        Assert.That((await JobAsync(jobId), await LinesAsync(jobId)), Is.EqualTo(((JobStatus.Success, false), 0)));
        Assert.That(await MarkAsync(Guid.NewGuid(), true), Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ACancelledJob_IsLeftAlone_ItsCancelTheLastLine()
    {
        var jobId = await EnqueueAsync(idempotent: false);
        await Scheduler.CancelJobAsync(jobId, "from a test");

        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.Conflict));

        Assert.That((await JobAsync(jobId), await LinesAsync(jobId)), Is.EqualTo(((JobStatus.Cancelled, false), 1)));
    }

    [Test]
    public async Task AMarkedJob_CanBeCancelled_TheCancelsLineAfterTheMarks()
    {
        var jobId = await EnqueueAsync(idempotent: false);
        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.OK));
        await Scheduler.CancelJobAsync(jobId, "from a test");

        var log = await _fixture.GetJobLogsAsync(jobId);
        Assert.That(new[] { "Marked", "Cancelled" }.Select(text => log.IndexOf(text, StringComparison.Ordinal)), Has.None.EqualTo(-1).And.Ordered, log);
    }

    // Many rounds of a race: whichever comes first, a cancel's line is the last.
    [Test]
    public async Task ACancelAtTheSameTime_StaysTheLastLine()
    {
        for (var i = 0; i < 20; i++)
        {
            var jobId = await EnqueueAsync(idempotent: false);
            await Task.WhenAll(
                Task.Run(() => Scheduler.CancelJobAsync(jobId, "from a test")),
                Task.Run(() => Scheduler.UpdateJobAsync(jobId, new JobUpdate { Idempotent = true }, "from a test")));

            var (status, marked) = await JobAsync(jobId);
            var log = await _fixture.GetJobLogsAsync(jobId);
            Assert.That(status, Is.EqualTo(JobStatus.Cancelled));
            Assert.That(await LinesAsync(jobId), Is.EqualTo(marked ? 2 : 1), log);
            Assert.That(log.LastIndexOf("[ilmarinen]", StringComparison.Ordinal), Is.EqualTo(log.IndexOf("[ilmarinen] Cancelled", StringComparison.Ordinal)), log);
        }
    }

    [TestCase(WorkerMode.PuntWhileInUse, true)]
    [TestCase(WorkerMode.Normal, false)]
    public async Task MarkingAJobOnAMachineInUse_PuntsItOnce_IfItsWorkerPuntsWhileInUse(WorkerMode mode, bool punted)
    {
        var (worker, jobId, assignment) = await RunningAsync(idempotent: false, mode);
        await worker.ReportAsync(worker.Running(jobId, assignment) with { Hold = WorkerHold.InUse });
        Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty);

        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.OK));

        Assert.That((await worker.SentAsync()).CancelledJobs, Is.EqualTo(punted ? new[] { jobId.ToString() } : Array.Empty<string>()));
        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.EqualTo(punted));
        Assert.That(await LinesAsync(jobId), Is.EqualTo(punted ? 2 : 1));
    }

    [Test]
    public async Task MarkingAJobWhoseWorkerIsAway_StopsItThroughTheResume()
    {
        var (worker, jobId, assignment) = await RunningAsync(idempotent: false, WorkerMode.PuntWhileInUse);
        await worker.ReportAsync(worker.Running(jobId, assignment) with { Hold = WorkerHold.InUse });
        await worker.Hub.OnDisconnectedAsync(null);

        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.False);

        await worker.ConnectAsync("conn-marker-again");
        var response = await worker.ResumeAsync(worker.Running(jobId, assignment) with { Hold = WorkerHold.InUse });
        Assert.That(response.AbortAssignments, Is.EqualTo(new[] { assignment }));
    }

    [Test]
    public async Task DuringAPunt_TheMarkCantBeTakenOff_AndTheJobIsQueuedAgain_AfterWhichItCan_AndItStillRuns()
    {
        var (worker, jobId, assignment) = await RunningAsync(idempotent: true);
        var started = (await _fixture.GetJobAsync(jobId)).StartedAt!.Value;
        Assert.That((await Scheduler.PuntJobAsync(jobId, started, force: true, "from a test"))!.Status, Is.EqualTo(PuntStatus.Requested));

        Assert.That(await MarkAsync(jobId, false), Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await MarkAsync(jobId, true), Is.EqualTo(HttpStatusCode.OK), "what it already is");

        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled));
        Assert.That(await JobAsync(jobId), Is.EqualTo((JobStatus.Queued, true)));

        Assert.That(await MarkAsync(jobId, false), Is.EqualTo(HttpStatusCode.OK));
        await worker.ReportAsync(worker.Idle());
        Assert.That((await worker.SentAsync()).Assignments.Count(a => a.Id == jobId), Is.EqualTo(2), "taking the mark off doesn't call off the run it is queued for");
    }

    [TestCase(true, JobStatus.Queued)]
    [TestCase(false, JobStatus.Failed)]
    public async Task ADiskStop_GoesByTheMarkAsItIsThen(bool to, JobStatus expected)
    {
        var (worker, jobId, assignment) = await RunningAsync(!to);
        Assert.That(await MarkAsync(jobId, to), Is.EqualTo(HttpStatusCode.OK));

        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Failed) with
        {
            DiskUse = new JobDiskUse { WorkspaceKind = WorkspaceKind.Ephemeral, WorkspaceFresh = true, UsedBytes = FakeDiskSpace.Gb, StoppedForDisk = true, FetchedBytes = 0, StoppedInFetch = false }
        });

        Assert.That((await JobAsync(jobId)).Status, Is.EqualTo(expected));
    }

    [Test]
    public async Task LinesBeforeTheFirstRun_DontHideItsOutput()
    {
        var jobId = await EnqueueAsync(idempotent: false);
        await MarkAsync(jobId, true);
        await MarkAsync(jobId, false);

        var worker = await DirectedWorker.ReadyAsync(_fixture, "late", "conn-late");
        var assignment = (await worker.SentAsync()).Assignments.Single().AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        foreach (var number in new[] { 1, 2 })
        {
            await worker.Hub.StreamLogs(new LogChunk { JobId = jobId, AssignmentId = assignment, SequenceNumber = number, Content = $"{{\"t\":\"o\",\"d\":\"output-{number}\\n\",\"ts\":1}}\n", Timestamp = DateTime.UtcNow });
        }
        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Success));

        var log = await _fixture.GetJobLogsAsync(jobId);
        var places = new[] { "Marked idempotent", "Marked not idempotent", "output-1", "output-2" }.Select(text => log.IndexOf(text, StringComparison.Ordinal)).ToList();
        Assert.That(places, Has.None.EqualTo(-1).And.Ordered, log);
    }
}
