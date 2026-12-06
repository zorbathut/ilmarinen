using Docker.DotNet.Models;
using Docker.DotNet;
using Ilmarinen.Docker;
using Ilmarinen.Scripting;
using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Core.Tests;

/// <summary>
/// A graceful stop sends SIGTERM that no step process ever receives and then sits out the stop timeout, so step containers must go straight to SIGKILL. Checked through the daemon's events rather than wall-clock time, which a loaded Docker daemon stretches unpredictably.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public class PipelineRunnerTeardownTests
{
    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(90);

    [Test]
    public async Task RunAsync_StepFinishes_KillsContainerWithoutStoppingIt()
    {
        var events = await RunWatchingStepContainerAsync("hostname > /workspace/cid", cancelOnceStarted: false);

        AssertKilledWithoutStop(events);
    }

    [Test]
    public async Task RunAsync_Cancelled_KillsContainerWithoutStoppingIt()
    {
        var events = await RunWatchingStepContainerAsync("hostname > /workspace/cid && sleep 300", cancelOnceStarted: true);

        AssertKilledWithoutStop(events);
    }

    private static void AssertKilledWithoutStop(IReadOnlyList<Message> events)
    {
        Assert.That(events.Select(e => e.Action), Does.Not.Contain("stop"), "a graceful stop only waits out its timeout");
        Assert.That(events.Where(e => e.Action == "kill").Select(e => e.Actor.Attributes["signal"]), Is.Not.Empty.And.All.EqualTo("9"), "the container should be killed with SIGKILL and nothing else");
    }

    [Test]
    public async Task RunAsync_Cancelled_RemovesWhatTheStepLeftOnItsNetwork()
    {
        var serviceName = $"svc-{Guid.NewGuid():N}";
        var workDir = Path.Combine(Path.GetTempPath(), $"ilmarinen-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            var scriptPath = Path.Combine(workDir, "service.csx");
            await File.WriteAllTextAsync(scriptPath, $$"""
                Step("cancel-me")
                    .Image("docker:cli")
                    .Run(async ctx => {
                        await ctx.StartService("redis:alpine", "{{serviceName}}");
                        await ctx.Shell("touch /workspace/started");
                        await ctx.Run("alpine:latest", "sleep", "300");
                    });
                """);

            var scriptResult = await PipelineScript.LoadAsync(scriptPath);
            using var runner = new PipelineRunner(workDir: workDir);
            using var runCts = new CancellationTokenSource();
            var run = runner.RunAsync(scriptResult.Steps, runCts.Token);

            var startedPath = Path.Combine(workDir, "started");
            var deadline = DateTime.UtcNow + Cap;
            while (!File.Exists(startedPath))
            {
                Assert.That(run.IsCompleted, Is.False, "the step should still be sleeping when it gets cancelled");
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the step never started its service");
                await Task.Delay(100);
            }
            await runCts.CancelAsync();
            await run.WaitAsync(Cap);

            // The step container is killed on cancel, so the shell that would have stopped the service died with it.
            Assert.That(await ServiceContainersAsync(serviceName), Is.Empty, "a cancelled step's services must not outlive the job");
            Assert.That(await NetworkExistsAsync(runner.NetworkName!), Is.False, "nothing left on the network means the network goes too");
            Assert.That(await ContainersOnNetworkAsync(runner.NetworkName!), Is.Empty, "nothing the step started may outlive the job, started or not");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    // What a step's docker run leaves when the step is killed between creating its container and starting it: not on the network's endpoint list, so only the network filter finds it.
    [Test]
    public async Task RunAsync_AContainerThatNeverStarted_IsGoneAfterTheRun()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"ilmarinen-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            var scriptPath = Path.Combine(workDir, "wait.csx");
            await File.WriteAllTextAsync(scriptPath, """
                Step("wait")
                    .Image("alpine:latest")
                    .Run(async ctx => {
                        await ctx.Shell("touch /workspace/started; while [ ! -f /workspace/go ]; do sleep 0.1; done");
                    });
                """);

            var scriptResult = await PipelineScript.LoadAsync(scriptPath);
            using var runner = new PipelineRunner(workDir: workDir);
            var run = runner.RunAsync(scriptResult.Steps);

            var deadline = DateTime.UtcNow + Cap;
            while (!File.Exists(Path.Combine(workDir, "started")))
            {
                Assert.That(run.IsCompleted, Is.False, "the step should be waiting");
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the step never started");
                await Task.Delay(100);
            }

            using var client = DockerClientFactory.Create();
            await client.Containers.CreateContainerAsync(new CreateContainerParameters
            {
                Image = "alpine:latest",
                Cmd = ["sleep", "300"],
                HostConfig = new HostConfig { NetworkMode = runner.NetworkName }
            });
            await File.WriteAllTextAsync(Path.Combine(workDir, "go"), "");
            Assert.That(await run.WaitAsync(Cap), Is.True);

            Assert.That(await ContainersOnNetworkAsync(runner.NetworkName!), Is.Empty);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_ImagesBuiltWithoutATag_AreGoneAfterTheRun_AndTaggedOnesStay()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"ilmarinen-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var keptTag = $"ilmarinen-test-keep:{Guid.NewGuid():N}";
        using var client = DockerClientFactory.Create();

        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir, "Dockerfile"), $"FROM alpine:latest\nLABEL ilmarinen-test={Guid.NewGuid():N}\n");
            var scriptPath = Path.Combine(workDir, "build.csx");
            await File.WriteAllTextAsync(scriptPath, $$"""
                Step("build")
                    .Image("docker:cli")
                    .Run(async ctx => {
                        var untagged = await ctx.BuildImage("/workspace/Dockerfile", null, "/workspace");
                        await ctx.BuildImage("/workspace/Dockerfile", "{{keptTag}}", "/workspace");
                        await ctx.Shell($"printf '%s' {untagged.Reference} > /workspace/untagged");
                    });
                """);

            var scriptResult = await PipelineScript.LoadAsync(scriptPath);
            using var runner = new PipelineRunner(workDir: workDir);
            Assert.That(await runner.RunAsync(scriptResult.Steps).WaitAsync(Cap), Is.True);

            var untaggedTag = await File.ReadAllTextAsync(Path.Combine(workDir, "untagged"));
            Assert.Multiple(async () =>
            {
                Assert.That(untaggedTag, Does.StartWith("ilmarinen-build:"));
                Assert.That(await ImageExistsAsync(client, untaggedTag), Is.False, "an image built without a tag is the run's");
                Assert.That(await ImageExistsAsync(client, keptTag), Is.True, "a tag the script chose is the script's");
            });
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            if (await ImageExistsAsync(client, keptTag))
            {
                await client.Images.DeleteImageAsync(keptTag, new ImageDeleteParameters());
            }
        }
    }

    private static async Task<bool> ImageExistsAsync(DockerClient client, string reference)
    {
        try
        {
            await client.Images.InspectImageAsync(reference);
            return true;
        }
        catch (DockerImageNotFoundException)
        {
            return false;
        }
    }

    private static async Task<IList<ContainerListResponse>> ContainersOnNetworkAsync(string name)
    {
        using var client = DockerClientFactory.Create();
        return await client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["network"] = new Dictionary<string, bool> { [name] = true }
            }
        });
    }

    private static async Task<bool> NetworkExistsAsync(string name)
    {
        using var client = DockerClientFactory.Create();
        var networks = await client.Networks.ListNetworksAsync(new NetworksListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["name"] = new Dictionary<string, bool> { [name] = true }
            }
        });
        return networks.Any(n => n.Name == name);
    }

    private static async Task<IList<ContainerListResponse>> ServiceContainersAsync(string serviceName)
    {
        using var client = DockerClientFactory.Create();
        return await client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["name"] = new Dictionary<string, bool> { [serviceName] = true }
            }
        });
    }

    /// <summary>Runs a one-step pipeline whose shell writes the container's ID (its hostname) to the workspace, and returns the daemon's kill, stop and destroy events for that container once it has been destroyed.</summary>
    private static async Task<IReadOnlyList<Message>> RunWatchingStepContainerAsync(string shell, bool cancelOnceStarted)
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"ilmarinen-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            var scriptPath = Path.Combine(workDir, "teardown.csx");
            await File.WriteAllTextAsync(scriptPath, $$"""
                Step("probe")
                    .Image("alpine:latest")
                    .Run(async ctx => {
                        await ctx.Shell("{{shell}}");
                    });
                """);
            var cidPath = Path.Combine(workDir, "cid");

            // Watch from a second before the run, so events the daemon emits before the stream is established are replayed rather than missed.
            using var client = DockerClientFactory.Create();
            using var watchCts = new CancellationTokenSource(Cap);
            var events = new List<Message>();
            var watch = client.System.MonitorEventsAsync(
                new ContainerEventsParameters
                {
                    Since = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1).ToString(),
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["type"] = new Dictionary<string, bool> { ["container"] = true },
                        ["event"] = new Dictionary<string, bool> { ["kill"] = true, ["stop"] = true, ["destroy"] = true }
                    }
                },
                new SyncProgress<Message>(m =>
                {
                    lock (events)
                    {
                        events.Add(m);
                    }
                }),
                watchCts.Token);

            var scriptResult = await PipelineScript.LoadAsync(scriptPath);
            using var runner = new PipelineRunner(workDir: workDir);
            using var runCts = new CancellationTokenSource();
            var run = runner.RunAsync(scriptResult.Steps, runCts.Token);

            if (cancelOnceStarted)
            {
                while (!File.Exists(cidPath) || new FileInfo(cidPath).Length == 0)
                {
                    Assert.That(run.IsCompleted, Is.False, "the step should still be sleeping when it gets cancelled");
                    await Task.Delay(100);
                }
                await runCts.CancelAsync();
            }

            await run.WaitAsync(Cap);
            var cid = (await File.ReadAllTextAsync(cidPath)).Trim();
            Assert.That(cid, Has.Length.EqualTo(12), "the step container's hostname should be its short ID");

            // Waiting for destroy means a missed or broken subscription fails by timing out, never by passing with no events.
            var deadline = DateTime.UtcNow + Cap;
            List<Message> mine;
            while (true)
            {
                lock (events)
                {
                    mine = events.Where(e => e.Actor.ID.StartsWith(cid, StringComparison.Ordinal)).ToList();
                }
                if (mine.Any(e => e.Action == "destroy"))
                {
                    break;
                }
                Assert.That(watch.IsFaulted, Is.False, () => $"the event watch failed: {watch.Exception}");
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the step container was never destroyed");
                await Task.Delay(100);
            }

            await watchCts.CancelAsync();
            try
            {
                await watch;
            }
            catch (OperationCanceledException) when (watchCts.IsCancellationRequested)
            {
                // The event stream only ever ends by being cancelled.
            }
            return mine;
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    /// <summary>Reports on the caller's thread; Progress&lt;T&gt; would post to the thread pool, so an event could arrive after the check that looks for it.</summary>
    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public SyncProgress(Action<T> report)
        {
            _report = report;
        }

        public void Report(T value)
        {
            _report(value);
        }
    }
}
