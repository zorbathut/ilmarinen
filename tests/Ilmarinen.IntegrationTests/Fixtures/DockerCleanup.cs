using Docker.DotNet;
using Docker.DotNet.Models;
using Ilmarinen.Docker;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Runs once before all integration tests to clean up stale Docker networks
/// left behind by previous test runs whose processes no longer exist.
/// Must be in the global namespace so NUnit treats it as an assembly-level SetUpFixture.
/// </summary>
[SetUpFixture]
public class DockerCleanup
{
    /// <summary>
    /// Limits concurrent Docker network creation to avoid exhausting Docker's address pool.
    /// Capacity is computed from Docker's configured address pools minus existing networks.
    /// Acquire before creating a pipeline network; release after the network is removed.
    /// </summary>
    public static SemaphoreSlim NetworkSemaphore { get; private set; } = null!;

    [OneTimeSetUp]
    public async Task ReapAndComputeCapacity()
    {
        using var client = CreateDockerClient();

        // What earlier runs left once their process is provably dead; the same reaper the worker and the CLI run. See CLAUDE.md "Docker cleanup".
        var owner = await ResourceOwner.DetectAsync(client, default);
        var report = await new DockerReaper(client, owner, message => TestContext.Progress.WriteLine($"Docker reaper: {message}")).ReapAsync(default);
        TestContext.Progress.WriteLine($"Docker reaper removed {report.ContainersRemoved} containers, {report.NetworksRemoved} networks and {report.ImagesRemoved} images; {report.Leftovers.Count} leftovers it can't judge");

        var capacity = await ComputeAvailableNetworkCapacityAsync(client, owner);
        NetworkSemaphore = new SemaphoreSlim(capacity, capacity);

        TestContext.Progress.WriteLine(
            $"Docker network semaphore initialized with capacity {capacity}");
    }

    /// <summary>Whether a network is one a process in our own PID namespace made, and so one a run like this one will eventually remove.</summary>
    internal static bool IsOwnNetwork(IDictionary<string, string> labels, string? ownPidNamespace)
    {
        return ownPidNamespace != null && OwnerClaim.From(labels).PidNamespace == ownPidNamespace;
    }

    /// <summary>
    /// Computes how many Docker bridge networks we can safely create concurrently.
    /// Reads Docker's default address pools and subtracts existing networks.
    /// </summary>
    private static async Task<int> ComputeAvailableNetworkCapacityAsync(DockerClient client, ResourceOwner? owner)
    {
        // Docker's built-in default is ~31 bridge networks (172.17.0.0/12 with /16 subnets).
        const int fallbackPoolSize = 31;

        int totalSubnets = fallbackPoolSize;

        var info = await client.System.GetSystemInfoAsync();
        var pools = info.DefaultAddressPools;

        if (pools != null && pools.Count > 0)
        {
            // Each pool has a Base (e.g. "10.42.0.0/16") and Size (e.g. 26). Total subnets per pool = 2^(Size - BasePrefix).
            totalSubnets = 0;
            foreach (var pool in pools)
            {
                var slashIndex = pool.Base.IndexOf('/');
                if (slashIndex < 0 || !int.TryParse(pool.Base[(slashIndex + 1)..], out var basePrefix))
                    continue;

                if (pool.Size <= basePrefix)
                    continue;

                totalSubnets += 1 << (int)(pool.Size - basePrefix);
            }

            if (totalSubnets == 0)
                totalSubnets = fallbackPoolSize;
        }

        // Subtract networks that already exist and that no test run of ours will remove: everything but our own namespace's
        var ownPidNamespace = owner?.PidNamespace;
        var existingNetworks = await client.Networks.ListNetworksAsync();
        var nonTestNetworks = existingNetworks.Count(n => !IsOwnNetwork(n.Labels, ownPidNamespace));

        // Reserve headroom: leave 25% of capacity or at least 4 networks for other Docker usage
        var reserved = Math.Max(4, totalSubnets / 4);
        var available = totalSubnets - nonTestNetworks - reserved;

        return Math.Max(1, Math.Min(available, Environment.ProcessorCount));
    }

    private static DockerClient CreateDockerClient()
    {
        var dockerHost = Environment.GetEnvironmentVariable("DOCKER_HOST");

        if (!string.IsNullOrEmpty(dockerHost))
            return new DockerClientConfiguration(new Uri(dockerHost)).CreateClient();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return new DockerClientConfiguration(new Uri("npipe://./pipe/docker_engine")).CreateClient();

        return new DockerClientConfiguration(new Uri("unix:///var/run/docker.sock")).CreateClient();
    }
}
