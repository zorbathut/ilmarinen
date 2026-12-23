using Ilmarinen.Protocol;
using Ilmarinen.Worker.Services;
using Ilmarinen.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using System.IO;
using System.Linq;
using System.Threading;
using System;
using static Ilmarinen.Core.Tests.GitTestRepos;

namespace Ilmarinen.Core.Tests;

/// <summary>The git mirrors a worker keeps, as things of its own.</summary>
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
            GitMirror.Sync(_root, remote, null, NullLogger.Instance, CancellationToken.None);
        }
    }

    private string MirrorPath(string remote)
    {
        return GitMirror.PathFor(_root, remote);
    }

    private static void Used(string path, int daysAgo)
    {
        Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysAgo));
    }

    [Test]
    public void AMirror_IsLastUsedWhenAJobStopsReadingIt()
    {
        var remote = Mirrored("a");
        Used(MirrorPath(remote), daysAgo: 9);

        _manager.UseMirror(remote).Dispose();

        Assert.That(Directory.GetLastWriteTimeUtc(MirrorPath(remote)), Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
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

        Assert.That(GitMirror.List(_root), Is.EquivalentTo(new[] { MirrorId.Of(busy), MirrorId.Of(idle) }));
        Assert.That(Directory.GetDirectories(Path.Combine(_root, ".mirrors")), Is.EquivalentTo(new[] { MirrorPath(busy), MirrorPath(busy) + ".tmp-0123", MirrorPath(busy) + ".old-4567", MirrorPath(idle) }));
        Assert.That(Directory.GetDirectories(_root).Select(Path.GetFileName), Is.EqualTo(new[] { ".mirrors" }), "nothing left aside");
    }
}
