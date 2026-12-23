using Ilmarinen.Protocol.Responses;
using Ilmarinen.Worker.Services;
using Ilmarinen.Worker;
using LibGit2Sharp;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class JobRunnerTests
{
    private string _root = null!;
    private string _repoDir = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"jobrunner-test-{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repoDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            ForceDeleteDirectory(_root);
        }
    }

    [Test]
    public async Task ExecuteAsync_ServerUnreachableWhenCommitIsReported_BuffersTheReportAndCarriesOn()
    {
        var headSha = InitRepoWithOneCommit();

        var config = new WorkerConfig
        {
            ServerUrl = "http://localhost:1",
            WorkerKey = "unused",
            WorkspacePath = Path.Combine(_root, "workspaces")
        };
        var job = new JobAssignment
        {
            Id = Guid.NewGuid(),
            AssignmentId = Guid.NewGuid(),
            MinFreeBytes = 0,
            RepoUrl = _repoDir,
            Ref = "master",
            // Missing on purpose: the runner stops right after reporting the commit, before anything would need Docker.
            ScriptPath = "missing.csx"
        };

        var buffer = new MessageBuffer();
        var logger = new LoggerCapture();
        var sender = new BufferedHubSender(() => null, buffer, logger);
        var runner = new JobRunner(
            config,
            new WorkspaceManager(config, NullLogger<WorkspaceManager>.Instance),
            job,
            sender,
            logger,
            new LogCollector(job.Id, job.AssignmentId, sender, logger),
            metrics: null,
            new SetupClock(TimeProvider.System),
            Watch(config),
            takeWorkspace: _ => Task.CompletedTask);

        await runner.ExecuteAsync();

        // Buffering alone isn't the fix: the runner has to carry on past the report, as far as discovering the script is missing.
        Assert.That(logger.Entries, Has.Some.Matches<LoggerCapture.Entry>(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains(job.ScriptPath)),
            "the job must go on after a commit report the server couldn't take");

        var buffered = buffer.TryDequeue(out var message) ? message : null;
        Assert.That(buffered?.Method, Is.EqualTo("ReportCommit"),
            "a commit report the server can't take right now must wait for the next reconnect, not fail the job");
        Assert.That(buffered!.Args, Is.EqualTo(new object[] { job.Id, headSha }));
        Assert.That(buffer.IsEmpty, Is.True);
    }

    /// <summary>There is space for a second copy of the mirror, but it is the script's.</summary>
    [TestCase(0, true)]
    [TestCase(1_000_000_000, false)]
    public async Task ExecuteAsync_AnOvergrownMirror_IsRebuiltOnlyInSpaceTheJobDoesntNeed(long needed, bool rebuilt)
    {
        var config = new WorkerConfig { ServerUrl = "http://localhost:1", WorkerKey = "unused", WorkspacePath = Path.Combine(_root, "workspaces") };
        var job = new JobAssignment { Id = Guid.NewGuid(), AssignmentId = Guid.NewGuid(), MinFreeBytes = 0, DiskNeededBytes = needed, RepoUrl = _repoDir, Ref = "master", ScriptPath = "missing.csx" };
        InitRepoWithOneCommit();
        GitMirror.Sync(config.WorkspacePath, _repoDir, null, null, NullLogger.Instance, default);
        var filler = Path.Combine(GitMirror.PathFor(config.WorkspacePath, _repoDir), "objects", "pack", "filler-");
        for (var n = 0; n < 65; n++)
        {
            File.WriteAllText($"{filler}{n}.pack", "");
        }
        var logger = new LoggerCapture();
        var sender = new BufferedHubSender(() => null, new MessageBuffer(), logger);

        await new JobRunner(config, new WorkspaceManager(config, NullLogger<WorkspaceManager>.Instance), job, sender, logger, new LogCollector(job.Id, job.AssignmentId, sender, logger), metrics: null, new SetupClock(TimeProvider.System), new DiskWatch(new FixedDisk(), config.WorkspacePath, 0, logger), takeWorkspace: _ => Task.CompletedTask).ExecuteAsync();

        Assert.That(File.Exists($"{filler}0.pack"), Is.EqualTo(!rebuilt));
    }

    private sealed class FixedDisk : IDiskSpace
    {
        public DiskReading? Read(string path)
        {
            return new DiskReading(1_000_000_000, 2_000_000_000);
        }
    }

    private static DiskWatch Watch(WorkerConfig config)
    {
        return new DiskWatch(new UnreadableDisk(), config.WorkspacePath, 0, NullLogger.Instance);
    }

    private sealed class UnreadableDisk : IDiskSpace
    {
        public DiskReading? Read(string path)
        {
            return null;
        }
    }

    /// <summary>A punt or cancel arriving while the fetch hangs on a dead connection stops the job then and there.</summary>
    [Test]
    public void ExecuteAsync_CancelledWhileTheFetchHangs_StopsPromptly()
    {
        using var remote = new SilentRemote();
        var config = new WorkerConfig
        {
            ServerUrl = "http://localhost:1",
            WorkerKey = "unused",
            WorkspacePath = Path.Combine(_root, "workspaces")
        };
        var job = new JobAssignment
        {
            Id = Guid.NewGuid(),
            AssignmentId = Guid.NewGuid(),
            MinFreeBytes = 0,
            RepoUrl = remote.Url,
            Ref = "master",
            ScriptPath = "build.csx"
        };
        var logger = new LoggerCapture();
        var sender = new BufferedHubSender(() => null, new MessageBuffer(), logger);
        var setup = new SetupClock(TimeProvider.System);
        var runner = new JobRunner(
            config,
            new WorkspaceManager(config, NullLogger<WorkspaceManager>.Instance),
            job,
            sender,
            logger,
            new LogCollector(job.Id, job.AssignmentId, sender, logger),
            metrics: null,
            setup,
            Watch(config),
            takeWorkspace: _ => Task.CompletedTask);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var clock = Stopwatch.StartNew();

        Assert.CatchAsync<OperationCanceledException>(() => runner.ExecuteAsync(cancel.Token));

        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
        var times = setup.Read();
        Assert.That(times.FetchSeconds, Is.GreaterThan(0), "a stalled fetch shows in the time it took");
        Assert.That((times.LoadScriptSeconds, times.CheckoutSeconds), Is.EqualTo(((double?)null, (double?)null)), "never reached");
    }

    private string InitRepoWithOneCommit()
    {
        Repository.Init(_repoDir);
        using var repo = new Repository(_repoDir);
        repo.Refs.UpdateTarget("HEAD", "refs/heads/master");

        File.WriteAllText(Path.Combine(_repoDir, "README"), "test");
        Commands.Stage(repo, "README");
        var signature = new Signature("Test", "test@example.com", DateTimeOffset.UtcNow);
        return repo.Commit("initial", signature, signature).Sha;
    }

    private static void ForceDeleteDirectory(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }
}
