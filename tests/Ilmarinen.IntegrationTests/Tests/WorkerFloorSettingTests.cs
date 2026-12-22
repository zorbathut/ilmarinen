using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Ilmarinen.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>Setting a worker's floor on the server: what is stored, what dispatch judges the worker by, and what the worker is told to keep.</summary>
[TestFixture]
[Category("Integration")]
public class WorkerFloorSettingTests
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

    private WorkerRepository Workers
    {
        get { return _fixture.Services.GetRequiredService<WorkerRepository>(); }
    }

    private async Task<WorkerView> ViewAsync(Guid workerId)
    {
        return (await Workers.GetByIdAsync(workerId))!;
    }

    private async Task<JobStatus> StatusAsync(Guid jobId)
    {
        using var scope = _fixture.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>().Jobs.AsNoTracking().FirstAsync(j => j.Id == jobId)).Status;
    }

    private Task<Guid> EnqueueAsync()
    {
        return Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = _repo.Url, Ref = "master", ScriptPath = "pipeline.csx", GitTokenMode = GitTokenMode.None });
    }

    [Test]
    public async Task Setting_IsStored_AndBlankClearsItToTheDefault()
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, "floored");

        Assert.That(await Scheduler.SetWorkerMinFreeAsync(worker.WorkerId, "2.5"), Is.True);
        var view = await ViewAsync(worker.WorkerId);
        Assert.That(view.MinFreeBytesSetting, Is.EqualTo(5 * Gb / 2));
        Assert.That(view.MinFreeBytes, Is.EqualTo(5 * Gb / 2));
        Assert.That(view.MinFreeSource, Is.EqualTo(WorkerFloorSource.Set));

        Assert.That(await Scheduler.SetWorkerMinFreeAsync(worker.WorkerId, " "), Is.True);
        view = await ViewAsync(worker.WorkerId);
        Assert.That(view.MinFreeBytesSetting, Is.Null);
        Assert.That(view.MinFreeBytes, Is.EqualTo(WorkerFloor.DefaultBytes));
        Assert.That(view.MinFreeSource, Is.EqualTo(WorkerFloorSource.Default));
    }

    [TestCase("lots")]
    [TestCase("-1")]
    [TestCase("2000000")]
    public async Task Setting_Refused_StoresNothing(string text)
    {
        var worker = await DirectedWorker.RegisterAsync(_fixture, "floored");

        Assert.That(() => Scheduler.SetWorkerMinFreeAsync(worker.WorkerId, text), Throws.TypeOf<InvalidSubmissionException>());
        Assert.That((await ViewAsync(worker.WorkerId)).MinFreeBytesSetting, Is.EqualTo(Gb), "the harness's floor, untouched");
    }

    [Test]
    public async Task Setting_ANonexistentWorker_IsFalse()
    {
        Assert.That(await Scheduler.SetWorkerMinFreeAsync(Guid.NewGuid(), "5"), Is.False);
    }

    [Test]
    public async Task LoweringTheFloor_SendsAJobThatWaitedForRoom_WithTheFloorItWasJudgedBy()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "floored", "conn-floored");
        await worker.Hub.ReportWorkspaceUsage(new WorkspaceUsageReport { WorkspaceSizes = new Dictionary<string, long?>(), MirrorsSizeBytes = 0 });
        await worker.Hub.ReportDiskSpace(new DiskSpaceReport { FreeBytes = 20 * Gb, TotalBytes = 1000 * Gb });
        await Scheduler.SetWorkerMinFreeAsync(worker.WorkerId, "");

        // A script with no history needs only the floor: 20 GB free is above 5 GB but not the default 50.
        var jobId = await EnqueueAsync();
        Assert.That(await StatusAsync(jobId), Is.EqualTo(JobStatus.Queued));
        Assert.That((await worker.SentAsync()).Assignments, Is.Empty);

        await Scheduler.SetWorkerMinFreeAsync(worker.WorkerId, "5");

        Assert.That(await StatusAsync(jobId), Is.EqualTo(JobStatus.Running));
        var assignment = (await worker.SentAsync()).Assignments.Single();
        Assert.That(assignment.Id, Is.EqualTo(jobId));
        Assert.That(assignment.MinFreeBytes, Is.EqualTo(5 * Gb));
    }

    [Test]
    public async Task AWorkerWhoseDiskIsUnknown_IsSentTheFloorSetForIt()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "unmeasured", "conn-unmeasured");
        await Scheduler.SetWorkerMinFreeAsync(worker.WorkerId, "7");

        var jobId = await EnqueueAsync();

        var assignment = (await worker.SentAsync()).Assignments.Single();
        Assert.That(assignment.Id, Is.EqualTo(jobId));
        Assert.That(assignment.MinFreeBytes, Is.EqualTo(7 * Gb));
    }

    [Test]
    public async Task AWorkerBeforeV4_KeepsTheFloorItReports_UntilItUpdates()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "old", "conn-old", protocolVersion: 3);
        await worker.Hub.ReportDiskSpace(new DiskSpaceReport { FreeBytes = 100 * Gb, TotalBytes = 1000 * Gb, MinFreeBytes = 5 * Gb });

        Assert.That((await Workers.GetDisksAsync([worker.WorkerId]))[worker.WorkerId].MinFreeBytes, Is.EqualTo(5 * Gb));
        Assert.That((await ViewAsync(worker.WorkerId)).MinFreeSource, Is.EqualTo(WorkerFloorSource.Worker));

        // Updated, it keeps the floor set for it from its first job on, before any report of its own replaces the one it sent as v3.
        worker.Restart();
        await worker.ConnectAsync("conn-new");
        await worker.ResumeAsync(worker.Idle());

        Assert.That((await Workers.GetDisksAsync([worker.WorkerId]))[worker.WorkerId].MinFreeBytes, Is.EqualTo(Gb), "the harness's floor");
        Assert.That((await ViewAsync(worker.WorkerId)).MinFreeSource, Is.EqualTo(WorkerFloorSource.Set));
    }
}
