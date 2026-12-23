using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Worker.Services;
using Ilmarinen.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;
using static Ilmarinen.Core.Tests.GitTestRepos;

namespace Ilmarinen.Core.Tests;

/// <summary>The git mirrors a worker keeps, as things it can list, measure and delete.</summary>
[TestFixture]
public class WorkerMirrorTests
{
    private string _temp = null!;
    private string _root = null!;
    private WorkerConfig _config = null!;
    private WorkspaceManager _manager = null!;

    [SetUp]
    public void SetUp()
    {
        _temp = Path.Combine(Path.GetTempPath(), $"worker-mirror-test-{Guid.NewGuid():N}");
        _root = Path.Combine(_temp, "workspaces");
        Directory.CreateDirectory(_root);
        _config = new WorkerConfig { ServerUrl = "http://localhost", WorkspacePath = _root, WorkerKey = "test:01DUMMY00000000000000000000:AAAA:BBBB" };
        _manager = new WorkspaceManager(_config, NullLogger<WorkspaceManager>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        ForceDeleteDirectory(_temp);
    }

    /// <summary>A remote with one commit of incompressible content, and the mirror a job makes of it. Returns the remote's URL.</summary>
    private string Mirrored(string name)
    {
        var remote = Path.Combine(_temp, name);
        InitRepo(remote);
        var bytes = new byte[300_000];
        new Random(name.Length).NextBytes(bytes);
        WriteAndCommit(remote, "data.txt", Convert.ToBase64String(bytes));
        Sync(remote);
        return remote;
    }

    private void Sync(string remote)
    {
        using (_manager.UseMirror(remote))
        {
            GitMirror.Sync(_root, remote, null, null, NullLogger.Instance, CancellationToken.None);
        }
    }

    private string MirrorPath(string remote)
    {
        return GitMirror.PathFor(_root, remote);
    }

    private void Clone(string remote, string workspace)
    {
        using var mirror = new LibGit2Sharp.Repository(MirrorPath(remote));
        WorkspaceGitHelper.CloneWorkspace(MirrorPath(remote), Path.Combine(_root, workspace), remote, mirror.Head.Tip.Sha);
    }

    private static void Used(string path, int daysAgo)
    {
        Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysAgo));
    }

    private static JobAssignment Job(string repoUrl, long needed)
    {
        return new JobAssignment { Id = Guid.NewGuid(), AssignmentId = Guid.NewGuid(), RepoUrl = repoUrl, Ref = "master", ScriptPath = "p.csx", MinFreeBytes = 0, DiskNeededBytes = needed };
    }

    /// <summary>A disk with nothing free, however much is deleted: free space can lag behind deletions.</summary>
    private sealed class FullDisk : IDiskSpace
    {
        public DiskReading? Read(string path)
        {
            return new DiskReading(0, 1_000_000_000);
        }
    }

    [Test]
    public void AMirror_IsLastUsedWhenAJobStopsReadingIt()
    {
        var remote = Mirrored("a");
        Used(MirrorPath(remote), daysAgo: 9);
        Assert.That(_manager.DiscoverMirrors().Single().LastUsed, Is.EqualTo(DateTimeOffset.UtcNow.AddDays(-9)).Within(TimeSpan.FromMinutes(1)));

        _manager.UseMirror(remote).Dispose();

        var mirror = _manager.DiscoverMirrors().Single();
        Assert.That(mirror.LastUsed, Is.EqualTo(DateTimeOffset.UtcNow).Within(TimeSpan.FromMinutes(1)));
        Assert.That((mirror.Id, mirror.Repository), Is.EqualTo((MirrorId.Of(remote), remote)));
    }

    [Test]
    public void MakingRoom_TakesAMirrorOnlyAfterItsWorkspaces_WhateverItsOwnTimeStamp()
    {
        var remote = Mirrored("a");
        Clone(remote, "clone");
        Directory.CreateDirectory(Path.Combine(_root, "unrelated"));
        Used(MirrorPath(remote), daysAgo: 30);
        Used(Path.Combine(_root, "clone"), daysAgo: 5);
        Used(Path.Combine(_root, "unrelated"), daysAgo: 9);

        var deleted = new RoomMaker(_config, _manager, new FullDisk()).MakeRoom(Job("https://example.com/other", needed: long.MaxValue / 2), NullLogger.Instance);

        Assert.That(deleted.Select(d => (d.Kind, d.Name)), Is.EqualTo(new[] { (RoomKind.Workspace, "unrelated"), (RoomKind.Workspace, "clone"), (RoomKind.Mirror, MirrorId.Of(remote)) }));
        Assert.That(deleted.Select(d => d.Result.Status), Is.All.EqualTo(DeleteWorkspaceStatus.Success));
        Assert.That(Directory.Exists(MirrorPath(remote)), Is.False);
    }

    [Test]
    public async Task MakingRoom_StopsAtAMirrorBigEnough_AndNeverTakesTheJobsOwn()
    {
        var own = Mirrored("own");
        var old = Mirrored("old");
        var recent = Mirrored("recent");
        Used(MirrorPath(own), daysAgo: 30);
        Used(MirrorPath(old), daysAgo: 20);
        Used(MirrorPath(recent), daysAgo: 10);
        await _manager.MeasureUsageAsync(CancellationToken.None);

        var deleted = new RoomMaker(_config, _manager, new FullDisk()).MakeRoom(Job(own, needed: 100_000), NullLogger.Instance);

        Assert.That(deleted.Select(d => d.Name), Is.EqualTo(new[] { MirrorId.Of(old) }));
    }

    [Test]
    public void AMirrorInUse_IsNotDeleted_AndANewUseMakesItAgain()
    {
        var remote = Mirrored("a");
        Clone(remote, "clone");
        using (_manager.UseMirror(remote))
        {
            Assert.That(_manager.TryDeleteMirror(MirrorId.Of(remote), WorkspaceDeletionReason.Asked, null).Status, Is.EqualTo(DeleteWorkspaceStatus.InUse));
        }

        Assert.That(_manager.TryDeleteMirror(MirrorId.Of(remote), WorkspaceDeletionReason.Asked, null).Status, Is.EqualTo(DeleteWorkspaceStatus.Success));

        Assert.That(_manager.DiscoverMirrors(), Is.Empty);
        using (var clone = new LibGit2Sharp.Repository(Path.Combine(_root, "clone")))
        {
            Assert.That(clone.Head.Tip.Tree["data.txt"].Target.Peel<LibGit2Sharp.Blob>().Size, Is.GreaterThan(300_000), "the workspace is whole without its mirror");
        }
        var next = WriteAndCommit(remote, "data.txt", "v2");
        Sync(remote);
        WorkspaceGitHelper.FetchIntoWorkspace(Path.Combine(_root, "clone"), MirrorPath(remote));
        WorkspaceGitHelper.CheckoutCommit(Path.Combine(_root, "clone"), next);
        Assert.That(File.ReadAllText(Path.Combine(_root, "clone", "data.txt")), Is.EqualTo("v2"));
    }

    [TestCase("0123456789abcdef")]
    [TestCase("../clone")]
    [TestCase("")]
    public void AnIdThatIsNoMirror_IsNotFound(string id)
    {
        Mirrored("a");
        Directory.CreateDirectory(Path.Combine(_root, "clone"));

        Assert.That(_manager.TryDeleteMirror(id, WorkspaceDeletionReason.Asked, null).Status, Is.EqualTo(DeleteWorkspaceStatus.NotFound));
    }

    [Test]
    public async Task ADeletedMirror_IsRecordedAsOne()
    {
        var remote = Mirrored("a");
        await _manager.MeasureUsageAsync(CancellationToken.None);
        var records = new List<WorkspaceDeletionRecord>();
        _manager.Deleted += records.Add;

        _manager.TryDeleteMirror(MirrorId.Of(remote), WorkspaceDeletionReason.Asked, null);

        var record = records.Single();
        Assert.That((record.WorkspaceName, record.MirrorId, record.Repository, record.Reason), Is.EqualTo(((string?)null, MirrorId.Of(remote), remote, WorkspaceDeletionReason.Asked)));
        Assert.That(record.FreedBytesEstimate, Is.GreaterThan(300_000));
    }

    [Test]
    public async Task AMirrorsSize_LeavesWhatAWorkspaceSharesOutOfWhatDeletingItFrees()
    {
        var shared = Mirrored("shared");
        var alone = Mirrored("alone");
        Clone(shared, "clone");

        var sizes = (await _manager.MeasureUsageAsync(CancellationToken.None)).MirrorSizes!;

        Assert.That(sizes[MirrorId.Of(alone)]!.FreedBytes, Is.EqualTo(sizes[MirrorId.Of(alone)]!.TotalBytes));
        Assert.That(sizes[MirrorId.Of(shared)]!.TotalBytes - sizes[MirrorId.Of(shared)]!.FreedBytes, Is.GreaterThan(300_000));
    }

    [Test]
    public void AbandonedRebuilds_AreSwept_ButNotThoseOfAMirrorInUse_AndNeverListed()
    {
        var busy = Mirrored("busy");
        var idle = Mirrored("idle");
        foreach (var remote in new[] { busy, idle })
        {
            Directory.CreateDirectory(MirrorPath(remote) + ".tmp-0123");
            Directory.CreateDirectory(MirrorPath(remote) + ".old-4567");
        }

        using (_manager.UseMirror(busy))
        {
            _manager.SweepDeletions();
        }

        Assert.That(_manager.DiscoverMirrors().Select(m => m.Id), Is.EquivalentTo(new[] { MirrorId.Of(busy), MirrorId.Of(idle) }));
        Assert.That(Directory.GetDirectories(Path.Combine(_root, ".mirrors")), Is.EquivalentTo(new[] { MirrorPath(busy), MirrorPath(busy) + ".tmp-0123", MirrorPath(busy) + ".old-4567", MirrorPath(idle) }));
        Assert.That(Directory.GetDirectories(_root).Select(Path.GetFileName), Is.EqualTo(new[] { ".mirrors" }), "nothing left aside");
    }
}
