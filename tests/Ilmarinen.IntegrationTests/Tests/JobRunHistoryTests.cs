using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Net;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>The history of runs, one for each a worker reports over, whatever that does to its job, as GET /api/jobs/runs gives it.</summary>
[TestFixture]
[Category("Integration")]
public class JobRunHistoryTests
{
    private static readonly JobDiskUse Reused = new() { WorkspaceKind = WorkspaceKind.Named, WorkspaceName = "ws", WorkspaceFresh = false, UsedBytes = 7, StoppedForDisk = true, FetchedBytes = 3, StoppedInFetch = true };

    private IntegrationTestFixture _fixture = null!;
    private DirectedWorker _worker = null!;

    [SetUp]
    public async Task SetUp()
    {
        _fixture = new IntegrationTestFixture();
        await _fixture.SetupAsync();
        _worker = await DirectedWorker.ReadyAsync(_fixture, "history", "conn-history");
    }

    [TearDown]
    public async Task TearDown()
    {
        await _fixture.DisposeAsync();
    }

    [TestCase(JobStatus.Success)]
    [TestCase(JobStatus.Failed)]
    public async Task AFinishedRun_LeavesOneRow_HoweverOftenItIsReported(JobStatus status)
    {
        var (jobId, assignment) = await StartAsync();
        var outcome = DirectedWorker.Completed(jobId, assignment, status) with { DiskUse = Reused };

        await _worker.ReportAsync(outcome);
        await _worker.ReportAsync(outcome);

        var run = (await RunsAsync()).Single();
        Assert.That((run.AssignmentId, run.JobId, run.WorkerId, run.Status, run.Punted), Is.EqualTo((assignment, jobId, _worker.WorkerId, status, false)));
        Assert.That((run.WorkspaceKind, run.WorkspaceName, run.WorkspaceFresh, run.DiskUsedBytes, run.StoppedForDisk), Is.EqualTo(((WorkspaceKind?)WorkspaceKind.Named, "ws", (bool?)false, (long?)7, (bool?)true)));
        Assert.That((run.FetchedBytes, run.StoppedInFetch), Is.EqualTo(((long?)3, (bool?)true)));
        Assert.That(run.DurationSeconds, Is.EqualTo(1));
        Assert.That(run.EndedAt, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task ARunCancelledByHand_KeepsItsFigures()
    {
        var (jobId, assignment) = await StartAsync();
        Assert.That(await _fixture.CancelJobAsync(jobId), Is.True);

        await _worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled) with { DiskUse = Reused });

        var run = (await RunsAsync()).Single();
        Assert.That((run.AssignmentId, run.Status, run.Punted, run.WorkspaceName), Is.EqualTo((assignment, JobStatus.Cancelled, false, "ws")));
    }

    [Test]
    public async Task APuntedRunAndItsRerun_LeaveOneRowEach()
    {
        var (jobId, assignment) = await StartAsync();
        var startedAt = (await _fixture.GetJobAsync(jobId)).StartedAt!.Value;
        await Scheduler.PuntJobAsync(jobId, startedAt, force: true, "from a test");
        var stopped = DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled) with { DiskUse = Reused with { WorkspaceFresh = true } };
        await _worker.ReportAsync(stopped);
        // Its acknowledgement lost, say: the job is no longer punted by now.
        await _worker.ReportAsync(stopped);
        await _worker.ReportAsync(_worker.Idle());

        var rerun = (await _worker.SentAsync()).Assignments.Last(a => a.Id == jobId).AssignmentId;
        Assert.That(rerun, Is.Not.EqualTo(assignment));
        await _worker.ReportAsync(_worker.Running(jobId, rerun));
        await _worker.ReportAsync(DirectedWorker.Completed(jobId, rerun, JobStatus.Success) with { DiskUse = Reused });

        var runs = await RunsAsync();
        Assert.That(runs.Select(r => (r.AssignmentId, r.Status, r.Punted, r.WorkspaceFresh)), Is.EqualTo(new[] { (rerun, JobStatus.Success, false, (bool?)false), (assignment, JobStatus.Cancelled, true, (bool?)true) }), "newest first");
    }

    [Test]
    public async Task ARunThatFinishedBeforeItsPuntReachedIt_WasntPunted()
    {
        var (jobId, assignment) = await StartAsync();
        var startedAt = (await _fixture.GetJobAsync(jobId)).StartedAt!.Value;
        await Scheduler.PuntJobAsync(jobId, startedAt, force: true, "from a test");

        await _worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Success));

        var run = (await RunsAsync()).Single();
        Assert.That((run.Status, run.Punted), Is.EqualTo((JobStatus.Success, false)));
    }

    [Test]
    public async Task AJobHandedBack_OrOneTheServerDoesntHave_LeavesNoRow()
    {
        var (jobId, assignment) = await StartAsync();

        await _worker.ReportAsync(DirectedWorker.HandBack(jobId, assignment));
        var unknown = await _worker.ReportAsync(DirectedWorker.Completed(Guid.NewGuid(), Guid.NewGuid(), JobStatus.Success));

        Assert.That(unknown, Is.EqualTo(SessionAnswer.Ok), "acknowledged, so the worker lets go of it");
        Assert.That(await RunsAsync(), Is.Empty);
    }

    [Test]
    public async Task Since_LeavesOutTheEarlier_AndIsRequired()
    {
        var (jobId, assignment) = await StartAsync();
        await _worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Success));

        Assert.That(await RunsAsync(DateTimeOffset.UtcNow.AddHours(1)), Is.Empty);
        Assert.That((await _fixture.HttpClient.GetAsync("/api/jobs/runs")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await _fixture.HttpClient.GetAsync("/api/jobs/runs?since=lately")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task SetupAndFreeSpace_AreStored_AndMissingFromAWorkerBeforeV4()
    {
        var (first, firstAssignment) = await StartAsync();
        await _worker.ReportAsync(DirectedWorker.Completed(first, firstAssignment, JobStatus.Success) with
        {
            Setup = new JobSetup { TotalSeconds = 10, MakeRoomSeconds = 1, FetchSeconds = 2, LoadScriptSeconds = 3 },
            FreeBytesAtStart = 100,
            FreeBytesAtEnd = 90
        });
        await _worker.ReportAsync(_worker.Idle());
        var (second, secondAssignment) = await StartAsync();
        await _worker.ReportAsync(DirectedWorker.Completed(second, secondAssignment, JobStatus.Success));

        var runs = await RunsAsync();
        var full = runs.Single(r => r.JobId == first);
        Assert.That((full.SetupSeconds, full.MakeRoomSeconds, full.FetchSeconds, full.LoadScriptSeconds, full.CheckoutSeconds), Is.EqualTo(((double?)10, (double?)1, (double?)2, (double?)3, (double?)null)));
        Assert.That((full.FreeBytesAtStart, full.FreeBytesAtEnd), Is.EqualTo(((long?)100, (long?)90)));
        var older = runs.Single(r => r.JobId == second);
        Assert.That((older.SetupSeconds, older.FetchSeconds, older.FreeBytesAtStart, older.FreeBytesAtEnd, older.WorkspaceKind), Is.EqualTo(((double?)null, (double?)null, (long?)null, (long?)null, (WorkspaceKind?)null)));
    }

    private JobScheduler Scheduler
    {
        get { return _fixture.Services.GetRequiredService<JobScheduler>(); }
    }

    private async Task<(Guid JobId, Guid AssignmentId)> StartAsync()
    {
        var jobId = await Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = "/nonexistent/repo", Ref = "master", ScriptPath = "pipeline.csx", Idempotent = true });
        var assignment = (await _worker.SentAsync()).Assignments.Last(a => a.Id == jobId).AssignmentId;
        await _worker.ReportAsync(_worker.Running(jobId, assignment));
        return (jobId, assignment);
    }

    private async Task<List<JobRunInfo>> RunsAsync(DateTimeOffset? since = null)
    {
        var from = Uri.EscapeDataString((since ?? DateTimeOffset.UtcNow.AddDays(-1)).ToString("O"));
        return (await _fixture.HttpClient.GetFromJsonAsync<List<JobRunInfo>>($"/api/jobs/runs?since={from}"))!;
    }
}
