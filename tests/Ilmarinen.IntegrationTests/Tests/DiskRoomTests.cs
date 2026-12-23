using Ilmarinen.Database.Entities;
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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>Jobs go only to workers with room for them, learned from their scripts' latest runs; a worker makes that room by deleting its least recently used workspaces, or its own copy of the job's workspace when only a fresh start fits.</summary>
[TestFixture]
[Category("Integration")]
public class DiskRoomTests
{
    private const long Gb = FakeDiskSpace.Gb;

    private IntegrationTestFixture _fixture = null!;
    private TestGitRepository _repo = null!;

    [SetUp]
    public async Task SetUp()
    {
        _fixture = new IntegrationTestFixture();
        await _fixture.SetupAsync();
        _repo = new TestGitRepository();
    }

    [TearDown]
    public async Task TearDown()
    {
        _repo.Dispose();
        await _fixture.DisposeAsync();
    }

    private JobScheduler Scheduler
    {
        get { return _fixture.Services.GetRequiredService<JobScheduler>(); }
    }

    /// <summary>A finished run of the script, as a worker would have reported it, newer than any before it.</summary>
    private async Task RanAsync(string script, string workspace, bool fresh, long usedBytes)
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        var latest = await db.Jobs.Where(j => j.CompletedAt != null).MaxAsync(j => (DateTime?)j.CompletedAt) ?? DateTime.UtcNow.AddHours(-1);
        db.Jobs.Add(new Job
        {
            Id = Guid.NewGuid(),
            Status = JobStatus.Success,
            RepoUrl = _repo.Url,
            Ref = "master",
            ScriptPath = script,
            PriorityId = await _fixture.PriorityIdAsync(PriorityKind.Job, StandardPriority.Medium),
            CreatedAt = latest,
            StartedAt = latest,
            CompletedAt = latest.AddSeconds(1),
            WorkspaceKind = WorkspaceKind.Named,
            WorkspaceName = workspace,
            WorkspaceFresh = fresh,
            DiskUsedBytes = usedBytes,
            StoppedForDisk = false
        });
        await db.SaveChangesAsync();
    }

    private void AddScript(string script, string workspace)
    {
        _repo.AddFile(script, $$"""
            Workspace("{{workspace}}");
            Step("check")
                .Image("alpine:latest")
                .Run(async ctx => await ctx.Exec("echo", "Hello"));
            """);
        _repo.Commit($"Add {script}");
    }

    private async Task<JobInfo> RunAsync(string script)
    {
        var jobId = await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = _repo.Url, Ref = "master", ScriptPath = script });
        return await _fixture.WaitForJobCompletionAsync(jobId);
    }

    private async Task<WorkerView> WaitForWorkerAsync(Guid workerId, Func<WorkerView, bool> done, string what)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            using var scope = _fixture.Services.CreateScope();
            var view = (await scope.ServiceProvider.GetRequiredService<WorkerRepository>().GetByIdAsync(workerId))!;
            if (done(view))
            {
                return view;
            }
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
            {
                Assert.Fail($"never saw {what}");
            }
            await Task.Delay(100);
        }
    }

    private async Task<Job> JobRowAsync(Guid jobId)
    {
        using var scope = _fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>().Jobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
    }

    private static DiskSpaceReport Free(long gb)
    {
        return new DiskSpaceReport { FreeBytes = gb * Gb, TotalBytes = 1000 * Gb };
    }

    /// <summary>A paused worker with a roomy disk: no job goes to it, but a need is never taken to be more than it could give, so it keeps the needs in these tests from being capped.</summary>
    private async Task RoomyButPausedAsync()
    {
        var roomy = await DirectedWorker.ReadyAsync(_fixture, "roomy-paused", "conn-roomy-paused");
        await Scheduler.SetWorkerModeAsync(roomy.WorkerId, WorkerMode.Paused);
        await roomy.Hub.ReportDiskSpace(Free(500));
    }

    /// <summary>The worker as its page shows it.</summary>
    private async Task<WorkerView> ViewAsync(Guid workerId)
    {
        using var scope = _fixture.Services.CreateScope();
        var view = (await scope.ServiceProvider.GetRequiredService<WorkerRepository>().GetByIdAsync(workerId))!;
        return (await Scheduler.WithNoRoomAsync([view])).Single();
    }

    /// <summary>The worker as the workers list shows it.</summary>
    private async Task<WorkerView> ListedAsync(Guid workerId)
    {
        using var scope = _fixture.Services.CreateScope();
        var views = await scope.ServiceProvider.GetRequiredService<WorkerRepository>().GetAllAsync();
        return (await Scheduler.WithNoRoomAsync(views)).Single(w => w.Id == workerId);
    }

    private static WorkspaceUsageReport Usage(params (string Name, long Gb)[] workspaces)
    {
        return new WorkspaceUsageReport { WorkspaceSizes = workspaces.ToDictionary(w => w.Name, w => (long?)(w.Gb * Gb)), MirrorsSizeBytes = 0 };
    }

    private static readonly WorkspaceUsageReport NoWorkspaces = Usage();

    /// <summary>A ready worker whose disk, 1000 GB, has this much free and the rest in use by something other than Ilmarinen.</summary>
    private async Task<DirectedWorker> FullWorkerAsync(string name, long freeGb)
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, name, $"conn-{name}");
        await worker.Hub.ReportWorkspaceUsage(NoWorkspaces);
        await worker.Hub.ReportDiskSpace(Free(freeGb));
        return worker;
    }

    private Task<Guid> EnqueueAsync(string script, string? minWorkerPriority = null)
    {
        return Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = _repo.Url, Ref = "master", ScriptPath = script, GitTokenMode = GitTokenMode.None, MinWorkerPriority = minWorkerPriority });
    }

    [Test]
    public async Task AReadyWorker_FullOfSomethingElse_IsBlocked_WhileAJobItCouldTakeWaits()
    {
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 50 * Gb);
        await RoomyButPausedAsync();
        var worker = await FullWorkerAsync("full", freeGb: 10);
        Assert.That((await ViewAsync(worker.WorkerId)).NoRoom, Is.Null, "nothing is waiting");

        await EnqueueAsync("big.csx");

        var view = await ViewAsync(worker.WorkerId);
        Assert.That(view.NoRoom, Is.EqualTo(new NoRoomWorker(1, new DiskGap(NeededBytes: 50 * Gb, RoomBytes: 9 * Gb), OtherUseBytes: 990 * Gb)));
        Assert.That((await ListedAsync(worker.WorkerId)).NoRoom, Is.EqualTo(view.NoRoom), "the list and the worker's page agree");

        await worker.Hub.ReportDiskSpace(Free(100));
        Assert.That((await ViewAsync(worker.WorkerId)).NoRoom, Is.Null);
    }

    [Test]
    public async Task NoWorker_IsBlocked_ThatIsPaused_TooSmall_OrBelowTheJobsMinimum()
    {
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 50 * Gb);
        await RoomyButPausedAsync();
        var paused = await FullWorkerAsync("paused-full", freeGb: 10);
        await Scheduler.SetWorkerModeAsync(paused.WorkerId, WorkerMode.Paused);
        var small = await DirectedWorker.ReadyAsync(_fixture, "small", "conn-small");
        await small.Hub.ReportWorkspaceUsage(NoWorkspaces);
        await small.Hub.ReportDiskSpace(new DiskSpaceReport { FreeBytes = 10 * Gb, TotalBytes = 30 * Gb });

        var anyWorker = await EnqueueAsync("big.csx");

        Assert.That((await ViewAsync(paused.WorkerId)).NoRoom, Is.Null, "paused");
        Assert.That((await ViewAsync(small.WorkerId)).NoRoom, Is.Null, "29 GB however it is cleared");

        await Scheduler.CancelJobAsync(anyWorker, "from a test");
        var low = await FullWorkerAsync("low-full", freeGb: 10);
        await EnqueueAsync("big.csx", StandardPriority.High);
        Assert.That((await ViewAsync(low.WorkerId)).NoRoom, Is.Null, "the job wants a higher priority than it has");
    }

    [Test]
    public async Task ASleeperThatWouldBeWoken_IsBlocked_ByItsDiskAsLastHeard()
    {
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 50 * Gb);
        await RoomyButPausedAsync();
        var repo = _fixture.Services.GetRequiredService<WorkerRepository>();
        var sleeper = await DirectedWorker.RegisterAsync(_fixture, "sleeper");
        var unwakeable = await DirectedWorker.RegisterAsync(_fixture, "unwakeable");
        await repo.SetWakeMacAddressAsync(sleeper.WorkerId, "aa:bb:cc:dd:ee:01");
        foreach (var id in new[] { sleeper.WorkerId, unwakeable.WorkerId })
        {
            repo.SetWorkspaceUsage(id, NoWorkspaces);
            repo.SetDiskSpace(id, Free(10));
        }

        await EnqueueAsync("big.csx");

        Assert.That((await ViewAsync(sleeper.WorkerId)).NoRoom, Is.Not.Null);
        Assert.That((await ViewAsync(unwakeable.WorkerId)).NoRoom, Is.Null, "no address to wake it by");
        _fixture.Services.GetRequiredService<RecordingWakeSender>().Enabled = false;
        Assert.That((await ViewAsync(sleeper.WorkerId)).NoRoom, Is.Null, "waking is off");
    }

    [Test]
    public async Task ASleeper_IsJudgedByTheFloorSetForIt_OrIfOlderThanV4_TheOneItReported()
    {
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 50 * Gb);
        await RoomyButPausedAsync();
        var repo = _fixture.Services.GetRequiredService<WorkerRepository>();
        var sleeper = await DirectedWorker.RegisterAsync(_fixture, "sleeper");
        await repo.SetWakeMacAddressAsync(sleeper.WorkerId, "aa:bb:cc:dd:ee:03");
        repo.SetWorkspaceUsage(sleeper.WorkerId, NoWorkspaces);
        repo.SetDiskSpace(sleeper.WorkerId, Free(60));
        await EnqueueAsync("big.csx");
        Assert.That((await ViewAsync(sleeper.WorkerId)).NoRoom, Is.Null, "60 GB free holds 50 above a 1 GB floor");

        await Scheduler.SetWorkerMinFreeAsync(sleeper.WorkerId, "20");
        Assert.That((await ViewAsync(sleeper.WorkerId)).NoRoom, Is.Not.Null, "but not above 20");
        Assert.That((await Scheduler.GetUnsatisfiableJobsAsync()).NoRoomJobs, Has.Count.EqualTo(1));

        // It has never connected, so has no protocol version: as old as can be.
        repo.SetDiskSpace(sleeper.WorkerId, Free(60) with { MinFreeBytes = Gb });
        Assert.That((await ViewAsync(sleeper.WorkerId)).NoRoom, Is.Null, "a worker before v4 keeps the 1 GB it reports");
        Assert.That((await Scheduler.GetUnsatisfiableJobsAsync()).NoRoomJobs, Is.Empty);
    }

    [Test]
    public async Task ASleeper_IsJudgedByTheWorkspacesItWasLastHeardToHold()
    {
        // 100 GB: 10 free, an 80 GB workspace, 10 of other use. The job's 100 can't fit however the host is cleared; counting the workspace as other use too would say it could.
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 100 * Gb);
        await RoomyButPausedAsync();
        var repo = _fixture.Services.GetRequiredService<WorkerRepository>();
        var sleeper = await DirectedWorker.RegisterAsync(_fixture, "small-sleeper");
        await repo.SetWakeMacAddressAsync(sleeper.WorkerId, "aa:bb:cc:dd:ee:02");
        repo.SetWorkspaceUsage(sleeper.WorkerId, Usage(("other-ws", 80)));
        repo.SetDiskSpace(sleeper.WorkerId, new DiskSpaceReport { FreeBytes = 10 * Gb, TotalBytes = 100 * Gb });

        await EnqueueAsync("big.csx");

        Assert.That((await ViewAsync(sleeper.WorkerId)).NoRoom, Is.Null);
    }

    [Test]
    public async Task AJobWithoutRoom_WaitsAndIsReported_UntilTheWorkerReportsRoom()
    {
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 50 * Gb);
        await RoomyButPausedAsync();
        var worker = await DirectedWorker.ReadyAsync(_fixture, "room-worker", "conn-room");
        await worker.Hub.ReportDiskSpace(Free(10));

        var jobId = await Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = _repo.Url, Ref = "master", ScriptPath = "big.csx", GitTokenMode = GitTokenMode.None });

        Assert.That((await JobRowAsync(jobId)).Status, Is.EqualTo(JobStatus.Queued));
        var report = await Scheduler.GetUnsatisfiableJobsAsync();
        Assert.That(report.Jobs, Is.Empty, "it isn't waiting for priority");
        var noRoom = report.NoRoomJobs.Single();
        Assert.That(noRoom.Job.Id, Is.EqualTo(jobId));
        Assert.That(noRoom.NeededBytes, Is.EqualTo(50 * Gb));
        Assert.That(noRoom.MostRoomBytes, Is.EqualTo(9 * Gb), "10 free less the 1 kept free");

        // Nothing but the report: room appearing must be enough to dispatch.
        await worker.Hub.ReportDiskSpace(Free(100));

        var job = await JobRowAsync(jobId);
        Assert.That((job.Status, job.WorkerId), Is.EqualTo((JobStatus.Running, (Guid?)worker.WorkerId)));
        var assignment = (await worker.SentAsync()).Assignments.Single();
        Assert.That(assignment.PredictedWorkspace, Is.EqualTo("big-ws"));
        Assert.That(assignment.DiskNeededBytes, Is.EqualTo(50 * Gb));
        Assert.That(assignment.StartFresh, Is.False);
        Assert.That((await Scheduler.GetUnsatisfiableJobsAsync()).NoRoomJobs, Is.Empty);
    }

    [Test]
    public async Task AHolderWithRoomNeitherToReuseNorToStartAfresh_IsReported_WithWhatReusingNeeds()
    {
        await RanAsync("ws.csx", "ws", fresh: true, usedBytes: 20 * Gb);
        await RanAsync("ws.csx", "ws", fresh: false, usedBytes: 8 * Gb);
        await RoomyButPausedAsync();
        var holder = await DirectedWorker.RegisterAsync(_fixture, "holder");
        await holder.ConnectAsync("conn-holder", workspaces: [new WorkspaceInfo { Name = "ws", Path = "/data/workspaces/ws", LastUsed = DateTimeOffset.UtcNow }]);
        await holder.ResumeAsync(holder.Idle());
        await holder.Hub.ReportWorkspaceUsage(new WorkspaceUsageReport { WorkspaceSizes = new Dictionary<string, long?> { ["ws"] = 10 * Gb }, MirrorsSizeBytes = 0 });
        await holder.Hub.ReportDiskSpace(Free(5));

        // Reusing needs 8 + 1 of the 5 free; afresh, 20 + 1 of the 15 deleting it would leave.
        var jobId = await Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = _repo.Url, Ref = "master", ScriptPath = "ws.csx", GitTokenMode = GitTokenMode.None });

        Assert.That((await JobRowAsync(jobId)).Status, Is.EqualTo(JobStatus.Queued));
        var noRoom = (await Scheduler.GetUnsatisfiableJobsAsync()).NoRoomJobs.Single();
        Assert.That(noRoom.Job.Id, Is.EqualTo(jobId));
        Assert.That(noRoom.NeededBytes, Is.EqualTo(8 * Gb));
        Assert.That(noRoom.MostRoomBytes, Is.EqualTo(4 * Gb), "what reusing has to go on, without the copy it reuses");
    }

    [Test]
    public async Task AJobWithoutRoom_IsReported_WithTheNeedAndRoomOfTheWorkerNearestToHavingIt()
    {
        await RanAsync("ws.csx", "ws", fresh: true, usedBytes: 50 * Gb);
        await RanAsync("ws.csx", "ws", fresh: false, usedBytes: 8 * Gb);
        await RoomyButPausedAsync();
        // Reusing its copy, the holder needs 8 and has 5 - 1 = 4: 4 short. Afresh, the other needs 50 and has 46 - 1 = 45: 5 short.
        var holder = await DirectedWorker.RegisterAsync(_fixture, "holder");
        await holder.ConnectAsync("conn-holder", workspaces: [new WorkspaceInfo { Name = "ws", Path = "/data/workspaces/ws", LastUsed = DateTimeOffset.UtcNow }]);
        await holder.ResumeAsync(holder.Idle());
        await holder.Hub.ReportWorkspaceUsage(Usage(("ws", 10)));
        await holder.Hub.ReportDiskSpace(Free(5));
        await FullWorkerAsync("other", freeGb: 46);

        await EnqueueAsync("ws.csx");

        var noRoom = (await Scheduler.GetUnsatisfiableJobsAsync()).NoRoomJobs.Single();
        Assert.That((noRoom.NeededBytes, noRoom.MostRoomBytes), Is.EqualTo((8 * Gb, (long?)(4 * Gb))), "one worker's numbers, not one's need and another's room");
    }

    private string OwnMirror
    {
        get { return MirrorId.Of(_repo.Url); }
    }

    private static WorkspaceUsageReport MirrorOf(string id, long gb)
    {
        return NoWorkspaces with { MirrorSizes = new Dictionary<string, MirrorSize?> { [id] = new() { TotalBytes = gb * Gb, FreedBytes = gb * Gb } } };
    }

    /// <summary>A ready worker that lists these mirrors.</summary>
    private async Task<DirectedWorker> ListingAsync(string name, long freeGb, params string[] mirrors)
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, name);
        await worker.ConnectAsync($"conn-{name}", mirrors: mirrors.Select(m => new MirrorInfo { Id = m, LastUsed = DateTimeOffset.UtcNow }).ToList());
        await worker.ResumeAsync(worker.Idle());
        await worker.Hub.ReportDiskSpace(Free(freeGb));
        return worker;
    }

    [Test]
    public async Task AWorkerWithoutTheRepositorysMirror_IsToldToMakeRoomForIt_ThoughNoWorkerHasItAnyMore()
    {
        await RoomyButPausedAsync();
        var worker = await ListingAsync("fetcher", freeGb: 100, OwnMirror);
        await worker.Hub.ReportWorkspaceUsage(MirrorOf(OwnMirror, 30));
        await worker.Hub.MirrorDeleted(OwnMirror, new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Success });

        await EnqueueAsync("new.csx");

        var assignment = (await worker.SentAsync()).Assignments.Single();
        Assert.That((assignment.DiskNeededBytes, assignment.DiskNeededToReuseBytes), Is.EqualTo((30 * Gb, 30 * Gb)));
    }

    private async Task<WorkerDisk> DiskAsync(DirectedWorker worker)
    {
        return (await _fixture.Services.GetRequiredService<WorkerRepository>().GetDisksAsync([worker.WorkerId]))[worker.WorkerId];
    }

    [Test]
    public async Task AFetchThatRanOutOfDisk_RaisesTheMirrorsSize_AndNeverLowersIt_UntilItIsMeasured()
    {
        await RoomyButPausedAsync();
        var worker = await ListingAsync("raiser", freeGb: 400);

        Assert.That(await NeededAfterAsync(null), Is.Zero, "nothing is known yet");
        Assert.That(await NeededAfterAsync(Stopped(inFetch: true, fetchedGb: 10)), Is.EqualTo(20 * Gb));
        Assert.That(await NeededAfterAsync(Stopped(inFetch: true, fetchedGb: 3)), Is.EqualTo(20 * Gb));
        Assert.That(await NeededAfterAsync(Stopped(inFetch: false, fetchedGb: 50)), Is.EqualTo(20 * Gb), "the script ran out, not the fetch");
        await worker.Hub.ReportWorkspaceUsage(MirrorOf(OwnMirror, 12));
        Assert.That(await NeededAfterAsync(null), Is.EqualTo(12 * Gb));

        JobDiskUse Stopped(bool inFetch, long fetchedGb)
        {
            return new JobDiskUse { WorkspaceKind = WorkspaceKind.Unknown, UsedBytes = 0, StoppedForDisk = true, FetchedBytes = fetchedGb * Gb, StoppedInFetch = inFetch };
        }

        // What the next job is said to need, once one has ended this way
        async Task<long> NeededAfterAsync(JobDiskUse? diskUse)
        {
            if (diskUse != null)
            {
                await RunOneAsync(diskUse);
            }
            return await RunOneAsync(new JobDiskUse { WorkspaceKind = WorkspaceKind.Unknown });
        }

        async Task<long> RunOneAsync(JobDiskUse ended)
        {
            var id = await EnqueueAsync("raise.csx");
            var assignment = (await worker.SentAsync()).Assignments.Single(a => a.Id == id);
            await worker.ReportAsync(worker.Running(id, assignment.AssignmentId));
            Assert.That(await worker.Hub.ReportCommit(id, new string('a', 40)), Is.EqualTo(SessionAnswer.Ok));
            Assert.That((await DiskAsync(worker)).Mirrors!.Keys, Is.EqualTo(new[] { OwnMirror }), "fetched, by the time there is a commit to report");
            await worker.ReportAsync(DirectedWorker.Completed(id, assignment.AssignmentId, ended.StoppedForDisk ? JobStatus.Failed : JobStatus.Success) with { DiskUse = ended, Mirrors = [] });
            await worker.ReportAsync(worker.Idle());
            return assignment.DiskNeededBytes;
        }
    }

    [Test]
    public async Task AJobWhoseMirrorWasDeleted_MakesRoomToFetchItAgain()
    {
        var workerId = await _fixture.StartWorkerAsync();
        AddScript("a.csx", "ws-a");
        using var other = new TestGitRepository();
        other.AddFile("p.csx", """
            Workspace("ws-other");
            Step("check").Image("alpine:latest").Run(async ctx => await ctx.Exec("echo", "Hello"));
            """);
        other.Commit("Add script");
        Assert.That((await RunAsync("a.csx")).Status, Is.EqualTo(JobStatus.Success));
        var otherJob = await _fixture.SubmitJobAsync(new JobSubmission { RepoUrl = other.Url, Ref = "master", ScriptPath = "p.csx" });
        await _fixture.WaitForJobCompletionAsync(otherJob);
        await WaitForWorkerAsync(workerId, v => v.Workspaces.Count == 2 && v.Workspaces.All(w => w.Measured), "both workspaces measured");
        // Its real mirror is tiny; it is remembered as 30 GB
        var root = _fixture.WorkerWorkspacePath!;
        Assert.That((await _fixture.HttpClient.DeleteAsync($"/api/workers/{workerId}/mirrors/{OwnMirror}")).IsSuccessStatusCode, Is.True);
        using (var scope = _fixture.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MirrorSizeRepository>().RaiseAsync(OwnMirror, 15 * Gb);
        }

        // 20 GB free until the other workspace goes, which gives 40; the fetch takes 30 of what there is
        var ownPath = Path.Combine(root, ".mirrors", $"{OwnMirror}.git");
        _fixture.WorkerDisk.Follow = () => 40 * Gb + (Directory.Exists(Path.Combine(root, "ws-other")) ? -20 * Gb : 0) - (Directory.Exists(ownPath) ? 30 * Gb : 0);
        // Dispatch knows only of the plenty reported before
        var job = await RunAsync("a.csx");

        Assert.That(job.Status, Is.EqualTo(JobStatus.Success));
        Assert.That(Directory.Exists(Path.Combine(root, "ws-other")), Is.False, "deleted to make room for the fetch");
        Assert.That((job.DiskUse!.FetchedBytes, job.DiskUse.UsedBytes), Is.EqualTo(((long?)(30 * Gb), (long?)0)), "the fetch isn't the script's");
    }

    [Test]
    public async Task AWorkerBelowItsFloor_MakesRoomFirst_AndTheJobRuns()
    {
        var workerId = await _fixture.StartWorkerAsync();
        AddScript("a.csx", "old-a");
        AddScript("next.csx", "next-ws");
        Assert.That((await RunAsync("a.csx")).Status, Is.EqualTo(JobStatus.Success));
        await WaitForWorkerAsync(workerId, v => v.Workspaces.Any(w => w.Name == "old-a" && w.Measured), "the workspace measured");

        // The server last heard of plenty; by the time the job arrives the disk is below the floor, until the old workspace goes.
        var oldA = Path.Combine(_fixture.WorkerWorkspacePath!, "old-a");
        _fixture.WorkerDisk.Follow = () => Directory.Exists(oldA) ? Gb / 2 : 20 * Gb;
        var job = await RunAsync("next.csx");

        Assert.That(job.Status, Is.EqualTo(JobStatus.Success), "the watch starts only once room is made");
        Assert.That(job.DiskUse!.StoppedForDisk, Is.False);
        Assert.That(Directory.Exists(oldA), Is.False);
        using var scope = _fixture.Services.CreateScope();
        var run = (await scope.ServiceProvider.GetRequiredService<RunHistoryRepository>().GetRunsAsync(DateTimeOffset.UtcNow.AddHours(-1))).Single(r => r.JobId == job.Id);
        Assert.That((run.FreeBytesAtStart, run.FreeBytesAtEnd), Is.EqualTo(((long?)(Gb / 2), (long?)(20 * Gb))), "before making room, and after the run");
    }

    [Test]
    public async Task MakingRoom_DeletesTheLeastRecentlyUsedWorkspace_AndNoMore()
    {
        var workerId = await _fixture.StartWorkerAsync();
        AddScript("a.csx", "old-a");
        AddScript("b.csx", "old-b");
        AddScript("big.csx", "big-ws");
        Assert.That((await RunAsync("a.csx")).Status, Is.EqualTo(JobStatus.Success));
        Assert.That((await RunAsync("b.csx")).Status, Is.EqualTo(JobStatus.Success));
        await WaitForWorkerAsync(workerId, v => v.Workspaces.Count(w => w.Measured && w.SizeBytes > 0) == 2, "both workspaces measured");

        // Short by a byte of what the next run took last time, plus the 1 GB floor: deleting the older workspace covers it.
        await RanAsync("big.csx", "big-ws", fresh: true, usedBytes: 10 * Gb);
        _fixture.WorkerDisk.FreeBytes = 11 * Gb - 1;
        await WaitForWorkerAsync(workerId, v => v.DiskSpace?.FreeBytes == 11 * Gb - 1, "the free space reported");
        var job = await RunAsync("big.csx");

        Assert.That(job.Status, Is.EqualTo(JobStatus.Success));
        var root = _fixture.WorkerWorkspacePath!;
        Assert.That(Directory.Exists(Path.Combine(root, "old-a")), Is.False, "least recently used");
        Assert.That(Directory.Exists(Path.Combine(root, "old-b")), Is.True, "deleting the first was enough");
        Assert.That(Directory.Exists(Path.Combine(root, "big-ws")), Is.True);
        await WaitForWorkerAsync(workerId, v => !v.Workspaces.Any(w => w.Name == "old-a"), "the server forgetting the deleted workspace");

        using var scope = _fixture.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<RunHistoryRepository>();
        var run = (await history.GetRunsAsync(DateTimeOffset.UtcNow.AddHours(-1))).Single(r => r.JobId == job.Id);
        var phases = new[] { run.MakeRoomSeconds, run.FetchSeconds, run.LoadScriptSeconds, run.CheckoutSeconds };
        Assert.That(phases, Has.None.Null, "a finished run went through every phase");
        Assert.That(run.SetupSeconds, Is.GreaterThanOrEqualTo(phases.Sum()).And.LessThanOrEqualTo(run.DurationSeconds));
        var deletion = (await history.GetDeletionsAsync(DateTimeOffset.UtcNow.AddHours(-1))).Single();
        Assert.That((deletion.WorkspaceName, deletion.Reason, deletion.JobId, deletion.AssignmentId), Is.EqualTo(("old-a", WorkspaceDeletionReason.MakeRoom, (Guid?)job.Id, (Guid?)run.AssignmentId)));
        Assert.That(deletion.FreedBytesEstimate, Is.GreaterThan(0));
    }

    [Test]
    public async Task AWorkspaceThatGrewTooBigToReuse_IsMadeAfresh()
    {
        var workerId = await _fixture.StartWorkerAsync();
        AddScript("hog.csx", "hog");
        Assert.That((await RunAsync("hog.csx")).Status, Is.EqualTo(JobStatus.Success));
        await WaitForWorkerAsync(workerId, v => v.Workspaces.Any(w => w.Name == "hog" && w.Measured), "the workspace measured");

        // Reusing it took 10 GB last time; a fresh start takes next to nothing, and there are 5 GB to spare.
        await RanAsync("hog.csx", "hog", fresh: true, usedBytes: 1024 * 1024);
        await RanAsync("hog.csx", "hog", fresh: false, usedBytes: 10 * Gb);
        _fixture.WorkerDisk.FreeBytes = 6 * Gb;
        await WaitForWorkerAsync(workerId, v => v.DiskSpace?.FreeBytes == 6 * Gb, "the free space reported");
        var job = await RunAsync("hog.csx");

        Assert.That(job.Status, Is.EqualTo(JobStatus.Success));
        Assert.That(job.DiskUse!.WorkspaceName, Is.EqualTo("hog"));
        Assert.That(job.DiskUse.WorkspaceFresh, Is.True, "the worker deleted its copy first");
    }
}
