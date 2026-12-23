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

/// <summary>Deleting a worker's git mirrors by hand, and what the server takes its mirrors to be worth when it looks for room for a job.</summary>
[TestFixture]
[Category("Integration")]
public class MirrorDeletionTests
{
    private const long Gb = FakeDiskSpace.Gb;
    private const string Mirror = "0123456789abcdef";
    private static readonly DeleteWorkspaceResult Gone = new() { Status = DeleteWorkspaceStatus.Success };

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

    private WorkerRepository Workers
    {
        get { return _fixture.Services.GetRequiredService<WorkerRepository>(); }
    }

    private static MirrorInfo Info(string id)
    {
        return new MirrorInfo { Id = id, Repository = "github.com/Org/Repo", LastUsed = DateTimeOffset.UtcNow };
    }

    private static WorkspaceUsageReport Usage(string id, long freedGb)
    {
        return new WorkspaceUsageReport { WorkspaceSizes = new Dictionary<string, long?>(), MirrorsSizeBytes = freedGb * Gb, MirrorSizes = new Dictionary<string, MirrorSize?> { [id] = new() { TotalBytes = freedGb * Gb, FreedBytes = freedGb * Gb } } };
    }

    private async Task<DirectedWorker> WithMirrorAsync(string name)
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, name);
        await worker.ConnectAsync($"conn-{name}", mirrors: [Info(Mirror)]);
        await worker.ResumeAsync(worker.Idle());
        return worker;
    }

    private async Task<IReadOnlyDictionary<string, long?>?> CountedAsync(DirectedWorker worker)
    {
        return (await Workers.GetDisksAsync([worker.WorkerId]))[worker.WorkerId].Mirrors;
    }

    private Task<System.Net.Http.HttpResponseMessage> DeleteAsync(Guid workerId, string mirrorId)
    {
        return _fixture.HttpClient.DeleteAsync($"/api/workers/{workerId}/mirrors/{mirrorId}");
    }

    /// <summary>Waits until the worker has been sent the delete, so an answer finds the request waiting.</summary>
    private static async Task WaitForDeleteAsync(DirectedWorker worker)
    {
        var clock = Stopwatch.StartNew();
        while (!(await worker.SentAsync()).Messages.Contains($"DeleteMirror {Mirror}"))
        {
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "the delete was never sent");
            await Task.Delay(20);
        }
    }

    [Test]
    public async Task ADeletedMirror_LeavesTheRoomTheServerCounts_EvenIfAnOlderMeasurementArrivesAfter()
    {
        var worker = await WithMirrorAsync("mirror-room");
        await worker.Hub.ReportWorkspaceUsage(Usage(Mirror, 40));
        Assert.That(await CountedAsync(worker), Is.EqualTo(new Dictionary<string, long?> { [Mirror] = 40 * Gb }));

        await worker.Hub.MirrorDeleted(Mirror, Gone);
        Assert.That(await CountedAsync(worker), Is.Empty);

        await worker.Hub.ReportWorkspaceUsage(Usage(Mirror, 40));
        Assert.That(await CountedAsync(worker), Is.Empty);
        var view = (await Workers.GetByIdAsync(worker.WorkerId))!;
        Assert.That((view.Mirrors!.Count, view.ShowsMirrors), Is.EqualTo((0, false)), "though the total says there is something");
    }

    [Test]
    public async Task AMirrorAStaleListBroughtBack_GoesOnceTheWorkerSaysItHasNone()
    {
        var worker = await WithMirrorAsync("mirror-stale");

        var request = DeleteAsync(worker.WorkerId, Mirror);
        await WaitForDeleteAsync(worker);
        await worker.Hub.MirrorDeleted(Mirror, new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.NotFound, Error = "gone" });

        Assert.That((await request).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Workers.GetByIdAsync(worker.WorkerId))!.Mirrors, Is.Empty);
    }

    [Test]
    public async Task ADelete_IsAnsweredByTheWorker_AndOneInUseIsAConflict()
    {
        var worker = await WithMirrorAsync("mirror-delete");

        var refused = DeleteAsync(worker.WorkerId, Mirror);
        await WaitForDeleteAsync(worker);
        // A workspace may have the mirror's id for a name; its answer is another's
        await worker.Hub.WorkspaceDeleted(Mirror, Gone);
        await worker.Hub.MirrorDeleted(Mirror, new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.InUse });
        Assert.That((await refused).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await Workers.GetByIdAsync(worker.WorkerId))!.Mirrors, Has.Count.EqualTo(1));

        Assert.That((await DeleteAsync(worker.WorkerId, "fedcba9876543210")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await DeleteAsync(Guid.NewGuid(), Mirror)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await worker.SentAsync()).Messages.Count(m => m.StartsWith("DeleteMirror")), Is.EqualTo(1), "neither was sent to the worker");
    }

    [Test]
    public async Task AWorkerBeforeV5_HasNoMirrorsToCount_AndIsSentNoDelete()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "mirror-old", "conn-mirror-old", protocolVersion: 4);
        await worker.Hub.ReportWorkspaceUsage(new WorkspaceUsageReport { WorkspaceSizes = new Dictionary<string, long?>(), MirrorsSizeBytes = 40 * Gb });

        Assert.That(await CountedAsync(worker), Is.Null);
        Assert.That((await DeleteAsync(worker.WorkerId, Mirror)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await worker.SentAsync()).Messages, Has.None.StartsWith("DeleteMirror"));
        var view = (await Workers.GetByIdAsync(worker.WorkerId))!;
        Assert.That((view.Mirrors, view.ShowsMirrors), Is.EqualTo(((IReadOnlyList<MirrorView>?)null, true)), "their total still shows");
    }

    [Test]
    public async Task DeletingAMirrorByHand_IsRecorded_AndTheNextJobMakesItAgain()
    {
        var workerId = await _fixture.StartWorkerAsync();
        using var repo = new TestGitRepository();
        repo.AddFile("pipeline.csx", """
            Workspace("kept");
            Step("check").Image("alpine:latest").Run(async ctx => await ctx.Exec("echo", "hi"));
            """);
        repo.Commit("Add pipeline");
        await RunAsync(repo);
        var mirror = (await Workers.GetByIdAsync(workerId))!.Mirrors!.Single();
        Assert.That(mirror.Id, Is.EqualTo(MirrorId.Of(repo.Url)));

        var response = await DeleteAsync(workerId, mirror.Id);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(Directory.GetDirectories(Path.Combine(_fixture.WorkerWorkspacePath!, ".mirrors")), Is.Empty);
        Assert.That((await Workers.GetByIdAsync(workerId))!.Mirrors, Is.Empty);
        var deletion = await WaitForDeletionAsync();
        Assert.That((deletion.WorkspaceName, deletion.MirrorId, deletion.Repository, deletion.Reason), Is.EqualTo(((string?)null, mirror.Id, mirror.Repository, WorkspaceDeletionReason.Asked)));

        await RunAsync(repo);
        Assert.That((await Workers.GetByIdAsync(workerId))!.Mirrors!.Select(m => m.Id), Is.EqualTo(new[] { mirror.Id }));
    }

    [Test]
    public async Task AMirrorAJobIsReading_CannotBeDeleted_UntilTheJobIsDoneWithIt()
    {
        var workerId = await _fixture.StartWorkerAsync();
        using var repo = new TestGitRepository();
        // The script itself runs in the worker, before the checkout is made from the mirror: it says it is there, and waits to be let on
        var reached = Path.Combine(_fixture.WorkerWorkspacePath!, ".test-reached");
        var letOn = Path.Combine(_fixture.WorkerWorkspacePath!, ".test-let-on");
        repo.AddFile("pipeline.csx", $$"""
            System.IO.File.WriteAllText("{{reached}}", "");
            System.Threading.SpinWait.SpinUntil(() => System.IO.File.Exists("{{letOn}}"), 30000);
            Step("check").Image("alpine:latest").Run(async ctx => await ctx.Exec("echo", "hi"));
            """);
        repo.Commit("Add pipeline");
        var jobId = await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = repo.Url, Ref = "master", ScriptPath = "pipeline.csx" });
        var clock = Stopwatch.StartNew();
        while (!File.Exists(reached))
        {
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "the job never got to its script");
            await Task.Delay(50);
        }

        var id = MirrorId.Of(repo.Url);
        Assert.That(_fixture.WorkerWorkspaces!.TryDeleteMirror(id, WorkspaceDeletionReason.Asked, null).Status, Is.EqualTo(DeleteWorkspaceStatus.InUse));
        File.WriteAllText(letOn, "");
        Assert.That((await _fixture.WaitForJobCompletionAsync(jobId)).Status, Is.EqualTo(JobStatus.Success));

        Assert.That((await DeleteAsync(workerId, id)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AQueuedJob_IsJudgedWithoutItsOwnMirrorsSpace()
    {
        const string repoUrl = "https://example.com/Org/Repo.git";
        await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = repoUrl, Ref = "master", ScriptPath = "pipeline.csx" });

        using var scope = _fixture.Services.CreateScope();
        var queued = await scope.ServiceProvider.GetRequiredService<JobRepository>().GetQueuedForDispatchAsync([]);

        Assert.That(queued.Single().Dispatch.Mirror, Is.EqualTo(MirrorId.Of(repoUrl)));
    }

    [Test]
    public async Task AMirrorDeletedToMakeRoom_IsReportedAndRecordedAsAMirror()
    {
        var workerId = await _fixture.StartWorkerAsync();
        const string script = """
            Step("check").Image("alpine:latest").Run(async ctx => await ctx.Exec("echo", "hi"));
            """;
        using var old = new TestGitRepository();
        old.AddFile("pipeline.csx", script);
        old.Commit("Add pipeline");
        using var next = new TestGitRepository();
        next.AddFile("pipeline.csx", script);
        next.Commit("Add pipeline");
        await RunAsync(old);

        // The server last heard of plenty; the disk is below the floor until the old mirror goes
        var oldMirror = Path.Combine(_fixture.WorkerWorkspacePath!, ".mirrors", $"{MirrorId.Of(old.Url)}.git");
        _fixture.WorkerDisk.Follow = () => Directory.Exists(oldMirror) ? Gb / 2 : 20 * Gb;
        await RunAsync(next);

        Assert.That((await Workers.GetByIdAsync(workerId))!.Mirrors!.Select(m => m.Id), Is.EqualTo(new[] { MirrorId.Of(next.Url) }));
        var deletion = await WaitForDeletionAsync();
        Assert.That((deletion.MirrorId, deletion.WorkspaceName, deletion.Reason), Is.EqualTo((MirrorId.Of(old.Url), (string?)null, WorkspaceDeletionReason.MakeRoom)));
        Assert.That(deletion.JobId, Is.Not.Null);
    }

    private async Task RunAsync(TestGitRepository repo)
    {
        var jobId = await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = repo.Url, Ref = "master", ScriptPath = "pipeline.csx" });
        Assert.That((await _fixture.WaitForJobCompletionAsync(jobId)).Status, Is.EqualTo(JobStatus.Success));
    }

    private async Task<WorkspaceDeletionInfo> WaitForDeletionAsync()
    {
        var since = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"));
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var deletions = await _fixture.HttpClient.GetFromJsonAsync<List<WorkspaceDeletionInfo>>($"/api/workers/workspace-deletions?since={since}");
            if (deletions!.Count > 0)
            {
                return deletions.Single();
            }
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "the deletion was never recorded");
            await Task.Delay(100);
        }
    }
}
