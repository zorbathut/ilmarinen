using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Net;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>The history of workspaces workers deleted, from the worker that did it to GET /api/workers/workspace-deletions.</summary>
[TestFixture]
[Category("Integration")]
public class WorkspaceDeletionHistoryTests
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
    public async Task ADeleteAskedFor_IsRecorded_WithNoRun()
    {
        var workerId = await _fixture.StartWorkerAsync();
        Directory.CreateDirectory(Path.Combine(_fixture.WorkerWorkspacePath!, "by-hand"));

        var response = await _fixture.HttpClient.DeleteAsync($"/api/workers/{workerId}/workspaces/by-hand");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var deletion = await WaitForDeletionAsync("by-hand");
        Assert.That((deletion.WorkerId, deletion.Reason, deletion.JobId, deletion.AssignmentId), Is.EqualTo((workerId, WorkspaceDeletionReason.Asked, (Guid?)null, (Guid?)null)));
        Assert.That(deletion.DeletedAt, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task ADeleteQueuedBehindTheRunningJob_IsRecordedOnce_AsAskedFor()
    {
        var workerId = await _fixture.StartWorkerAsync();
        using var repo = new TestGitRepository();
        repo.AddFile("pipeline.csx", """
            Workspace("busy");
            Step("wait").Image("alpine:latest").Run(async ctx => await ctx.Exec("sleep", "6"));
            """);
        repo.Commit("Add pipeline");
        var jobId = await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = repo.Url, Ref = "master", ScriptPath = "pipeline.csx" });
        var clock = Stopwatch.StartNew();
        while (!Directory.Exists(Path.Combine(_fixture.WorkerWorkspacePath!, "busy")))
        {
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), "the job never made its workspace");
            await Task.Delay(50);
        }

        var response = await _fixture.HttpClient.DeleteAsync($"/api/workers/{workerId}/workspaces/busy");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(await DeletionsAsync(), Is.Empty, "refused while the job has it");
        await _fixture.WaitForJobCompletionAsync(jobId);

        var deletion = await WaitForDeletionAsync("busy");
        Assert.That((deletion.Reason, deletion.JobId), Is.EqualTo((WorkspaceDeletionReason.Asked, (Guid?)null)));
        Assert.That(await DeletionsAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ADeletionWhileTheWorkerIsAway_IsRecordedOnceItIsBack()
    {
        var workerId = await _fixture.StartWorkerAsync();
        Directory.CreateDirectory(Path.Combine(_fixture.WorkerWorkspacePath!, "offline"));
        var job = new JobAssignment { Id = await FinishedJobAsync(), AssignmentId = Guid.NewGuid(), RepoUrl = "r", Ref = "main", ScriptPath = "p.csx", MinFreeBytes = 0 };

        using (_fixture.Connections.HoldHandshakes())
        {
            _fixture.DropWorkerConnection(workerId);
            await _fixture.WaitForWorkerDisconnectAsync(workerId);
            _fixture.WorkerWorkspaces!.TryDelete("offline", WorkspaceDeletionReason.MakeRoom, job);
            Assert.That(await DeletionsAsync(), Is.Empty);
        }

        var deletion = await WaitForDeletionAsync("offline");
        Assert.That((deletion.Reason, deletion.JobId, deletion.AssignmentId), Is.EqualTo((WorkspaceDeletionReason.MakeRoom, (Guid?)job.Id, (Guid?)job.AssignmentId)));
    }

    [Test]
    public async Task ARecordSentTwice_AndLate_IsStoredOnce_AndLeavesTheWorkersListAlone()
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, "late-record");
        await worker.ConnectAsync("conn-late-record", workspaces: [new WorkspaceInfo { Name = "remade", Path = "/ws/remade", LastUsed = DateTimeOffset.UtcNow }]);
        var record = Record("remade", DateTimeOffset.UtcNow.AddHours(-1)) with { FreedBytesEstimate = 5 };

        // Before Resume, which is when a worker sends what it has held on to.
        Assert.That(await worker.Hub.RecordWorkspaceDeletion(record), Is.EqualTo(SessionAnswer.Ok));
        await worker.ResumeAsync(worker.Idle());
        Assert.That(await worker.Hub.RecordWorkspaceDeletion(record), Is.EqualTo(SessionAnswer.Ok));

        var deletion = (await DeletionsAsync()).Single();
        Assert.That((deletion.Id, deletion.WorkerId, deletion.FreedBytesEstimate), Is.EqualTo((record.Id, worker.WorkerId, (long?)5)));
        var view = await _fixture.Services.GetRequiredService<WorkerRepository>().GetByIdAsync(worker.WorkerId);
        Assert.That(view!.Workspaces.Select(w => w.Name), Is.EqualTo(new[] { "remade" }), "made again since");
    }

    [Test]
    public async Task ADeletionForAJobTheServerDoesntHave_IsStoredWithoutTheJob()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "unknown-job", "conn-unknown-job");
        var record = Record("orphan", DateTimeOffset.UtcNow) with { Reason = WorkspaceDeletionReason.MakeRoom, JobId = Guid.NewGuid(), AssignmentId = Guid.NewGuid() };

        Assert.That(await worker.Hub.RecordWorkspaceDeletion(record), Is.EqualTo(SessionAnswer.Ok), "a failure would keep the worker from reconnecting");

        var deletion = (await DeletionsAsync()).Single();
        Assert.That((deletion.Reason, deletion.JobId, deletion.AssignmentId), Is.EqualTo((WorkspaceDeletionReason.MakeRoom, (Guid?)null, record.AssignmentId)));
    }

    [Test]
    public async Task Since_LeavesOutTheEarlier_NewestFirst_AndIsRequired()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "since", "conn-since");
        var now = DateTimeOffset.UtcNow;
        foreach (var (name, hours) in new[] { ("old", 5), ("older-kept", 2), ("newest", 1) })
        {
            await worker.Hub.RecordWorkspaceDeletion(Record(name, now.AddHours(-hours)));
        }

        Assert.That((await DeletionsAsync(now.AddHours(-3))).Select(d => d.WorkspaceName), Is.EqualTo(new[] { "newest", "older-kept" }));
        Assert.That((await _fixture.HttpClient.GetAsync("/api/workers/workspace-deletions")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await _fixture.HttpClient.GetAsync("/api/workers/workspace-deletions?since=lately")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    private static WorkspaceDeletionRecord Record(string name, DateTimeOffset at)
    {
        return new WorkspaceDeletionRecord { Id = Guid.NewGuid(), WorkspaceName = name, DeletedAt = at, Reason = WorkspaceDeletionReason.Asked, LastUsed = at.AddDays(-1) };
    }

    /// <summary>A job that has run, for a deletion to have been for: its script is missing, so it ends at once.</summary>
    private async Task<Guid> FinishedJobAsync()
    {
        using var repo = new TestGitRepository();
        repo.AddFile("README", "test");
        repo.Commit("Add readme");
        var jobId = await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = repo.Url, Ref = "master", ScriptPath = "missing.csx" });
        await _fixture.WaitForJobCompletionAsync(jobId);
        return jobId;
    }

    private async Task<List<WorkspaceDeletionInfo>> DeletionsAsync(DateTimeOffset? since = null)
    {
        var from = Uri.EscapeDataString((since ?? DateTimeOffset.UtcNow.AddDays(-1)).ToString("O"));
        return (await _fixture.HttpClient.GetFromJsonAsync<List<WorkspaceDeletionInfo>>($"/api/workers/workspace-deletions?since={from}"))!;
    }

    private async Task<WorkspaceDeletionInfo> WaitForDeletionAsync(string name)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if ((await DeletionsAsync()).FirstOrDefault(d => d.WorkspaceName == name) is { } found)
            {
                return found;
            }
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), $"the deletion of {name} was never recorded");
            await Task.Delay(50);
        }
    }
}
