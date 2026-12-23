using Docker.DotNet.Models;
using Docker.DotNet;
using Ilmarinen.Docker;
using Ilmarinen.Protocol;
using NUnit.Framework;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Core.Tests;

/// <summary>
/// The reaper against the real daemon. It sweeps the whole daemon, as it does in production, so assertions look only at the objects each test made.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public class DockerReaperTests
{
    private const string TestImage = "alpine:latest";

    /// <summary>On everything these tests make. Some of it has owners no reaper can judge (a made-up namespace, a legacy label), which a test process killed mid-run would leave for good; the next run removes those an hour old.</summary>
    private const string FixtureLabel = "ilmarinen.core-tests.fixture";

    [OneTimeSetUp]
    public async Task PullTestImageAndRemoveOldFixtures()
    {
        Assume.That(OperatingSystem.IsLinux(), "owners are identified by Linux PID namespaces");
        using var client = DockerClientFactory.Create();
        await client.Images.CreateImageAsync(new ImagesCreateParameters { FromImage = "alpine", Tag = "latest" }, null, new Progress<JSONMessage>());

        var fixtureFilter = new Dictionary<string, IDictionary<string, bool>> { ["label"] = new Dictionary<string, bool> { [FixtureLabel] = true } };
        var cutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var container in await client.Containers.ListContainersAsync(new ContainersListParameters { All = true, Filters = fixtureFilter }))
        {
            if (container.Created.ToUniversalTime() < cutoff)
            {
                await client.Containers.RemoveContainerAsync(container.ID, new ContainerRemoveParameters { Force = true });
            }
        }
        foreach (var network in await client.Networks.ListNetworksAsync(new NetworksListParameters { Filters = fixtureFilter }))
        {
            if (network.Created.ToUniversalTime() < cutoff)
            {
                await client.Networks.DeleteNetworkAsync(network.ID);
            }
        }
    }

    [Test]
    public void NetworkNames_TheReaperMints_AreTheOnesItRecognizes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DockerReaper.IsRunNetworkName(DockerReaper.NewRunNetworkName()), Is.True);
            Assert.That(DockerReaper.IsRunNetworkName(DockerReaper.NewDiagnosticNetworkName()), Is.True);
            Assert.That(DockerReaper.IsRunNetworkName("ilmarinen-workerlauncher_default"), Is.False, "a compose project's network isn't a run's");
            Assert.That(DockerReaper.BuildTagFor(DockerReaper.NewRunNetworkName()), Does.Match("^ilmarinen-build:[0-9a-f]{32}-[0-9a-f]{32}$"));
        });
    }

    [Test]
    public async Task Reap_ANetworkOfADeadProcess_GoesWithItsOwnContainers_AndOnlyDetachesVisitors()
    {
        using var objects = new Objects();
        // Alive while the network is set up, since any reaper (a sibling test's included) may take a dead owner's network at once.
        using var owner = Process.Start("sleep", "60")!;
        var network = await objects.NetworkAsync(RunNetworkName(), (Self() with { Pid = owner.Id, StartTicks = LinuxInterop.GetProcessStartTicks(owner.Id)!.Value }).Labels());
        var member = await objects.ContainerAsync(network, null, start: false);
        var visitorNetwork = await objects.NetworkAsync($"zz-ilmarinen-test-{Guid.NewGuid():N}", Self().Labels());
        var visitor = await objects.ContainerAsync(visitorNetwork, null, start: true);
        await objects.Client.Networks.ConnectNetworkAsync(network, new NetworkConnectParameters { Container = visitor });
        owner.Kill();
        await owner.WaitForExitAsync();

        await ReaperFor(objects.Client).ReapAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(await GoesAsync(() => objects.NetworkExistsAsync(network)), Is.True);
            Assert.That(await GoesAsync(() => objects.ContainerExistsAsync(member)), Is.True, "a never-started container on the network is the run's");
            Assert.That(await objects.ContainerExistsAsync(visitor), Is.True, "a container that only connected to the network outlives it");
        });
    }

    [Test]
    public async Task Reap_AContainerWhoseOwnerContainerIsGone_IsRemoved()
    {
        using var objects = new Objects();
        var gone = await objects.ContainerAsync(null, null, start: false);
        var inspect = await objects.Client.Containers.InspectContainerAsync(gone);
        await objects.Client.Containers.RemoveContainerAsync(gone, new ContainerRemoveParameters { Force = true });
        var owner = Self() with { PidNamespace = "boot/pid:[1]", ContainerId = gone, ContainerStartedAt = inspect.State.StartedAt };
        var orphan = await objects.ContainerAsync(null, owner.Labels(), start: false);

        await ReaperFor(objects.Client).ReapAsync(default);

        Assert.That(await GoesAsync(() => objects.ContainerExistsAsync(orphan)), Is.True);
    }

    // The never-started container a cancelled step's docker run leaves once the run's network is deleted: it can never start again.
    [Test]
    public async Task Reap_AContainerOnAGoneRunNetwork_IsRemoved()
    {
        using var objects = new Objects();
        var network = await objects.NetworkAsync(RunNetworkName(), Self().Labels());
        var stranded = await objects.ContainerAsync(network, null, start: false);
        await objects.Client.Networks.DeleteNetworkAsync(network);

        await ReaperFor(objects.Client).ReapAsync(default);

        Assert.That(await GoesAsync(() => objects.ContainerExistsAsync(stranded)), Is.True);
    }

    [Test]
    public async Task Reap_AutoTaggedImages_GoWithTheirNetwork_AndScriptTagsStay()
    {
        using var objects = new Objects();
        var liveNetwork = await objects.NetworkAsync(RunNetworkName(), Self().Labels());
        var orphanTag = await objects.TagAsync(DockerReaper.BuildTagFor(RunNetworkName()));
        var liveTag = await objects.TagAsync(DockerReaper.BuildTagFor(liveNetwork));
        var scriptTag = await objects.TagAsync($"ilmarinen-build:{Guid.NewGuid():N}-mine");

        await ReaperFor(objects.Client).ReapAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(await GoesAsync(() => objects.TagExistsAsync(orphanTag)), Is.True, "its run's network is gone");
            Assert.That(await objects.TagExistsAsync(liveTag), Is.True, "its run's network still exists");
            Assert.That(await objects.TagExistsAsync(scriptTag), Is.True, "a tag the script chose isn't Ilmarinen's");
        });
    }

    [Test]
    public async Task Reap_ListsWhatItCantJudge_AndHidesWhatIsAlive()
    {
        using var objects = new Objects();
        var otherNamespace = await objects.NetworkAsync(RunNetworkName(), (Self() with { PidNamespace = "boot/pid:[1]" }).Labels());
        await objects.ContainerAsync(otherNamespace, null, start: false);
        var legacyDead = await objects.NetworkAsync(RunNetworkName(), new Dictionary<string, string> { ["ilmarinen.test.pid"] = "957", ["ilmarinen.test.pidns"] = "boot/pid:[1]" });
        var legacyAlive = await objects.NetworkAsync(RunNetworkName(), new Dictionary<string, string> { ["ilmarinen.test.pid"] = Environment.ProcessId.ToString(), ["ilmarinen.test.pidns"] = Self().PidNamespace });
        var newer = await objects.NetworkAsync(RunNetworkName(), new Dictionary<string, string> { [OwnerLabels.Version] = "2" });
        var own = await objects.NetworkAsync(RunNetworkName(), Self().Labels());
        var legacyTag = await objects.TagAsync($"ilmarinen-build:{Guid.NewGuid():N}");

        var report = await ReaperFor(objects.Client).ReapAsync(default);

        var listed = report.Leftovers.ToDictionary(l => l.Id);
        var networkIds = await objects.NetworkIdsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(listed[networkIds[otherNamespace]].Reason, Is.EqualTo(DockerLeftoverReason.UnknownOwner));
            Assert.That(listed[networkIds[otherNamespace]].MemberCount, Is.EqualTo(1));
            Assert.That(listed[networkIds[legacyDead]].Reason, Is.EqualTo(DockerLeftoverReason.Legacy));
            Assert.That(listed[networkIds[newer]].Reason, Is.EqualTo(DockerLeftoverReason.NewerSchema));
            Assert.That(listed[legacyTag].Reason, Is.EqualTo(DockerLeftoverReason.Legacy));
            Assert.That(listed, Does.Not.ContainKey(networkIds[legacyAlive]), "a legacy owner alive in our namespace is live work");
            Assert.That(listed, Does.Not.ContainKey(networkIds[own]));
        });
        Assert.That(await objects.NetworkExistsAsync(own), Is.True);
    }

    [Test]
    public async Task DeleteLeftover_JudgesAfresh()
    {
        using var objects = new Objects();
        var unknown = await objects.NetworkAsync(RunNetworkName(), (Self() with { PidNamespace = "boot/pid:[1]" }).Labels());
        var member = await objects.ContainerAsync(unknown, null, start: false);
        var own = await objects.NetworkAsync(RunNetworkName(), Self().Labels());
        var stranger = await objects.ContainerAsync(null, null, start: false);
        var ids = await objects.NetworkIdsAsync();
        var reaper = ReaperFor(objects.Client);

        var unknownResult = await reaper.DeleteLeftoverAsync(new DockerLeftoverRef { Kind = DockerLeftoverKind.Network, Id = ids[unknown] }, default);
        var ownResult = await reaper.DeleteLeftoverAsync(new DockerLeftoverRef { Kind = DockerLeftoverKind.Network, Id = ids[own] }, default);
        var strangerResult = await reaper.DeleteLeftoverAsync(new DockerLeftoverRef { Kind = DockerLeftoverKind.Container, Id = stranger }, default);
        var goneResult = await reaper.DeleteLeftoverAsync(new DockerLeftoverRef { Kind = DockerLeftoverKind.Network, Id = ids[unknown] }, default);

        Assert.Multiple(async () =>
        {
            Assert.That(unknownResult.Status, Is.EqualTo(DockerLeftoverDeleteStatus.Deleted));
            Assert.That(await GoesAsync(() => objects.ContainerExistsAsync(member)), Is.True, "a network goes with its own containers");
            Assert.That(ownResult.Status, Is.EqualTo(DockerLeftoverDeleteStatus.StillAlive));
            Assert.That(await objects.NetworkExistsAsync(own), Is.True);
            Assert.That(strangerResult.Status, Is.EqualTo(DockerLeftoverDeleteStatus.NotALeftover), "a container Ilmarinen didn't make is never deleted");
            Assert.That(await objects.ContainerExistsAsync(stranger), Is.True);
            Assert.That(goneResult.Status, Is.EqualTo(DockerLeftoverDeleteStatus.NotFound));
        });
    }

    /// <summary>Whether the object goes, given a moment: another reaper on the shared daemon can be removing it already, and then this one leaves it to that, which may not have finished.</summary>
    private static async Task<bool> GoesAsync(Func<Task<bool>> exists)
    {
        var clock = Stopwatch.StartNew();
        while (await exists())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10))
            {
                return false;
            }
            await Task.Delay(100);
        }
        return true;
    }

    // The reaper sweeps the whole shared daemon, so a warning may be about anybody's objects: shown, not failed on.
    private static DockerReaper ReaperFor(DockerClient client)
    {
        return new DockerReaper(client, Self(), message => TestContext.Progress.WriteLine($"Reaper warning: {message}"));
    }

    private static ResourceOwner Self()
    {
        return new ResourceOwner(LinuxInterop.GetPidNamespaceId()!, Environment.ProcessId, LinuxInterop.GetProcessStartTicks(Environment.ProcessId)!.Value, null, null);
    }

    private static string RunNetworkName()
    {
        return DockerReaper.NewRunNetworkName();
    }

    /// <summary>The objects a test makes, all removed at its end whatever the reaper did to them.</summary>
    private sealed class Objects : IDisposable
    {
        private readonly List<string> _containers = [];
        private readonly List<string> _networks = [];
        private readonly List<string> _tags = [];

        public DockerClient Client { get; } = DockerClientFactory.Create();

        public async Task<string> NetworkAsync(string name, IDictionary<string, string> labels)
        {
            await Client.Networks.CreateNetworkAsync(new NetworksCreateParameters { Name = name, Driver = "bridge", Labels = new Dictionary<string, string>(labels) { [FixtureLabel] = "1" } });
            _networks.Add(name);
            return name;
        }

        public async Task<string> ContainerAsync(string? network, IDictionary<string, string>? labels, bool start)
        {
            var created = await Client.Containers.CreateContainerAsync(new CreateContainerParameters
            {
                Image = TestImage,
                Cmd = ["sleep", "300"],
                Labels = new Dictionary<string, string>(labels ?? new Dictionary<string, string>()) { [FixtureLabel] = "1" },
                HostConfig = new HostConfig { NetworkMode = network }
            });
            _containers.Add(created.ID);
            if (start)
            {
                await Client.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
            }
            return created.ID;
        }

        public async Task<string> TagAsync(string tag)
        {
            var colon = tag.LastIndexOf(':');
            await Client.Images.TagImageAsync(TestImage, new ImageTagParameters { RepositoryName = tag[..colon], Tag = tag[(colon + 1)..] });
            _tags.Add(tag);
            return tag;
        }

        public async Task<Dictionary<string, string>> NetworkIdsAsync()
        {
            var networks = await Client.Networks.ListNetworksAsync(new NetworksListParameters());
            return networks.Where(n => _networks.Contains(n.Name)).ToDictionary(n => n.Name, n => n.ID);
        }

        public async Task<bool> NetworkExistsAsync(string name)
        {
            try
            {
                await Client.Networks.InspectNetworkAsync(name);
                return true;
            }
            catch (DockerNetworkNotFoundException)
            {
                return false;
            }
        }

        public async Task<bool> ContainerExistsAsync(string id)
        {
            try
            {
                await Client.Containers.InspectContainerAsync(id);
                return true;
            }
            catch (DockerContainerNotFoundException)
            {
                return false;
            }
        }

        public async Task<bool> TagExistsAsync(string tag)
        {
            try
            {
                await Client.Images.InspectImageAsync(tag);
                return true;
            }
            catch (DockerImageNotFoundException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            CleanUpAsync().GetAwaiter().GetResult();
            Client.Dispose();
        }

        private async Task CleanUpAsync()
        {
            foreach (var id in _containers)
            {
                try
                {
                    await Client.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true });
                }
                catch (DockerContainerNotFoundException)
                {
                    // The reaper, or the test, removed it.
                }
            }
            foreach (var name in _networks)
            {
                try
                {
                    await Client.Networks.DeleteNetworkAsync(name);
                }
                catch (DockerNetworkNotFoundException)
                {
                    // The reaper, or the test, removed it.
                }
            }
            foreach (var tag in _tags)
            {
                try
                {
                    await Client.Images.DeleteImageAsync(tag, new ImageDeleteParameters());
                }
                catch (DockerImageNotFoundException)
                {
                    // The reaper removed it.
                }
            }
        }
    }
}
