using Docker.DotNet.Models;
using Docker.DotNet;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Docker;

/// <summary>
/// Removes the Docker objects Ilmarinen made whose owner is provably dead, and lists the ones whose owner can't be judged either way. Everything a run makes is owned through its network: the network carries the owner labels, a container belongs to the network its network mode names, and an auto-tagged image to the network its tag names. Only a few standalone containers (test fixtures) carry owner labels of their own. Safe to run concurrently with live work and with other reapers on the same daemon. See CLAUDE.md "Docker cleanup".
/// </summary>
public sealed class DockerReaper
{
    private const string RunNetworkPrefix = "ilmarinen-";
    private const string DiagnosticNetworkPrefix = "ilmarinen-diag-";

    /// <summary>The names <see cref="NewRunNetworkName"/> and <see cref="NewDiagnosticNetworkName"/> mint, and only those: a compose project called "ilmarinen-something" never matches.</summary>
    private static readonly Regex RunNetworkName = new("^ilmarinen-(diag-)?[0-9a-f]{32}$");

    /// <summary>A name for a run's network. Minted here, beside the pattern that recognizes it, since a container on such a network is judged by whether the network still exists.</summary>
    public static string NewRunNetworkName()
    {
        return $"{RunNetworkPrefix}{Guid.NewGuid():N}";
    }

    /// <summary>A name for the diagnostic's scratch network; see <see cref="NewRunNetworkName"/>.</summary>
    public static string NewDiagnosticNetworkName()
    {
        return $"{DiagnosticNetworkPrefix}{Guid.NewGuid():N}";
    }

    internal static bool IsRunNetworkName(string name)
    {
        return RunNetworkName.IsMatch(name);
    }

    private const string BuildRepository = "ilmarinen-build";

    /// <summary>An auto-tagged image's tag: the guid of the network of the run that built it, then the build's own.</summary>
    private static readonly Regex BuildTag = new("^ilmarinen-build:([0-9a-f]{32})-[0-9a-f]{32}$");

    /// <summary>The tag older versions gave auto-tagged images, which names no network.</summary>
    private static readonly Regex LegacyBuildTag = new("^ilmarinen-build:[0-9a-f]{32}$");

    private readonly DockerClient _client;
    private readonly ResourceOwner? _self;
    private readonly Action<string> _warn;

    /// <param name="warn">Where failures go that aren't the expected races between concurrent reapers.</param>
    public DockerReaper(DockerClient client, ResourceOwner? self, Action<string> warn)
    {
        _client = client;
        _self = self;
        _warn = warn;
    }

    /// <summary>The tag for an image a run builds without one: removed when the run ends, or by a reaper once the run's network is gone.</summary>
    public static string BuildTagFor(string networkName)
    {
        return $"{BuildRepository}:{NetworkGuid(networkName)}-{Guid.NewGuid():N}";
    }

    /// <summary>The reference filter matching every tag <see cref="BuildTagFor"/> gives for a network.</summary>
    internal static string BuildTagFilterFor(string networkName)
    {
        return $"{BuildRepository}:{NetworkGuid(networkName)}-*";
    }

    private static string NetworkGuid(string networkName)
    {
        if (!IsRunNetworkName(networkName) || networkName.StartsWith(DiagnosticNetworkPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Not a run's network: {networkName}", nameof(networkName));
        }
        return networkName[RunNetworkPrefix.Length..];
    }

    /// <param name="NetworksStuck">Dead owners' networks that wouldn't go, with the daemon's reason: usually another reaper still emptying them, but one that stays on the list sweep after sweep is stuck.</param>
    public sealed record Report(int ContainersRemoved, int NetworksRemoved, int ImagesRemoved, IReadOnlyList<DockerLeftover> Leftovers, IReadOnlyList<string> NetworksStuck);

    /// <summary>One sweep: removes what dead owners left and returns what can't be judged, oldest first.</summary>
    public async Task<Report> ReapAsync(CancellationToken cancellationToken)
    {
        // Containers and images first, networks second: a container or image listed before its network existed can't be on (or named for) a network that appears afterwards, so a network missing from the later list really is gone rather than not yet made.
        var containers = await _client.Containers.ListContainersAsync(new ContainersListParameters { All = true }, cancellationToken);
        var images = await ListBuildImagesAsync(null, cancellationToken);
        var networks = await _client.Networks.ListNetworksAsync(new NetworksListParameters(), cancellationToken);

        var liveNetworks = networks.Select(n => n.Name).ToHashSet();
        var evidence = new DaemonEvidence(_client);
        var leftovers = new List<DockerLeftover>();
        var stuck = new List<string>();
        int containersRemoved = 0, networksRemoved = 0, imagesRemoved = 0;

        foreach (var container in containers)
        {
            var verdict = await ClassifyContainerAsync(container.Labels, container.HostConfig?.NetworkMode, name => Task.FromResult(liveNetworks.Contains(name)), evidence, cancellationToken);
            if (verdict == null)
            {
                continue;
            }
            if (verdict.Verdict == OwnerVerdict.Dead)
            {
                if (await RemoveContainerAsync(container.ID, cancellationToken))
                {
                    containersRemoved++;
                }
            }
            else if (verdict.Verdict == OwnerVerdict.Unknown)
            {
                leftovers.Add(new DockerLeftover
                {
                    Kind = DockerLeftoverKind.Container,
                    Id = container.ID,
                    Name = container.Names.FirstOrDefault()?.TrimStart('/') ?? container.ID[..12],
                    CreatedAt = new DateTimeOffset(container.Created.ToUniversalTime()),
                    Reason = verdict.Reason!.Value,
                    Owner = OwnerClaim.From(container.Labels).ToInfo()
                });
            }
        }

        foreach (var network in networks)
        {
            var claim = OwnerClaim.From(network.Labels);
            if (claim.Kind == OwnerClaimKind.None)
            {
                continue;
            }

            var judgment = await OwnerJudge.JudgeAsync(claim, _self, evidence, cancellationToken);
            if (judgment.Verdict == OwnerVerdict.Dead)
            {
                var (removed, stuckReason) = await RemoveNetworkAsync(network.Name, cancellationToken);
                if (removed)
                {
                    networksRemoved++;
                    liveNetworks.Remove(network.Name);
                }
                else if (stuckReason != null)
                {
                    stuck.Add($"{network.Name}: {stuckReason}");
                }
            }
            else if (judgment.Verdict == OwnerVerdict.Unknown)
            {
                leftovers.Add(new DockerLeftover
                {
                    Kind = DockerLeftoverKind.Network,
                    Id = network.ID,
                    Name = network.Name,
                    CreatedAt = new DateTimeOffset(network.Created.ToUniversalTime()),
                    Reason = judgment.Reason!.Value,
                    Owner = claim.ToInfo(),
                    MemberCount = containers.Count(c => c.NetworkSettings?.Networks?.ContainsKey(network.Name) == true)
                });
            }
        }

        foreach (var image in images)
        {
            foreach (var tag in image.RepoTags ?? [])
            {
                var verdict = await ClassifyBuildTagAsync(tag, name => Task.FromResult(liveNetworks.Contains(name)));
                if (verdict == null)
                {
                    continue;
                }
                if (verdict.Verdict == OwnerVerdict.Dead)
                {
                    if (await RemoveImageTagAsync(tag, cancellationToken) == DockerLeftoverDeleteStatus.Deleted)
                    {
                        imagesRemoved++;
                    }
                }
                else if (verdict.Verdict == OwnerVerdict.Unknown)
                {
                    leftovers.Add(new DockerLeftover
                    {
                        Kind = DockerLeftoverKind.Image,
                        Id = tag,
                        Name = tag,
                        CreatedAt = new DateTimeOffset(image.Created.ToUniversalTime()),
                        Reason = verdict.Reason!.Value,
                        SizeBytes = image.Size
                    });
                }
            }
        }

        return new Report(containersRemoved, networksRemoved, imagesRemoved, leftovers.OrderBy(l => l.CreatedAt).ThenBy(l => l.Id, StringComparer.Ordinal).ToList(), stuck);
    }

    /// <summary>
    /// Deletes one leftover an operator picked, after judging it afresh: only something that is still a leftover, or has since been proven dead, is deleted, so a stale page or a forged request can't make this delete arbitrary Docker objects.
    /// </summary>
    public async Task<DockerLeftoverDeleteResult> DeleteLeftoverAsync(DockerLeftoverRef leftover, CancellationToken cancellationToken)
    {
        var evidence = new DaemonEvidence(_client);
        switch (leftover.Kind)
        {
            case DockerLeftoverKind.Container:
            {
                ContainerInspectResponse container;
                try
                {
                    container = await _client.Containers.InspectContainerAsync(leftover.Id, cancellationToken);
                }
                catch (DockerContainerNotFoundException)
                {
                    return Result(DockerLeftoverDeleteStatus.NotFound);
                }
                // A name resolves too, but a leftover is named by its ID.
                if (container.ID != leftover.Id)
                {
                    return Result(DockerLeftoverDeleteStatus.NotALeftover);
                }

                var verdict = await ClassifyContainerAsync(container.Config?.Labels, container.HostConfig?.NetworkMode, name => NetworkExistsAsync(name, cancellationToken), evidence, cancellationToken);
                return await DeleteIfLeftoverAsync(verdict, () => RemoveContainerOrThrowAsync(leftover.Id, cancellationToken));
            }

            case DockerLeftoverKind.Network:
            {
                NetworkResponse network;
                try
                {
                    network = await _client.Networks.InspectNetworkAsync(leftover.Id, cancellationToken);
                }
                catch (DockerNetworkNotFoundException)
                {
                    return Result(DockerLeftoverDeleteStatus.NotFound);
                }
                if (network.ID != leftover.Id)
                {
                    return Result(DockerLeftoverDeleteStatus.NotALeftover);
                }

                var claim = OwnerClaim.From(network.Labels);
                var verdict = claim.Kind == OwnerClaimKind.None ? null : await OwnerJudge.JudgeAsync(claim, _self, evidence, cancellationToken);
                return await DeleteIfLeftoverAsync(verdict, () => RemoveNetworkOrThrowAsync(network.Name, cancellationToken));
            }

            case DockerLeftoverKind.Image:
            {
                var verdict = await ClassifyBuildTagAsync(leftover.Id, name => NetworkExistsAsync(name, cancellationToken));
                if (verdict == null)
                {
                    return Result(DockerLeftoverDeleteStatus.NotALeftover);
                }
                if (verdict.Verdict == OwnerVerdict.Alive)
                {
                    return Result(DockerLeftoverDeleteStatus.StillAlive);
                }
                return Result(await RemoveImageTagAsync(leftover.Id, cancellationToken));
            }

            default:
                return Result(DockerLeftoverDeleteStatus.NotALeftover);
        }
    }

    private static DockerLeftoverDeleteResult Result(DockerLeftoverDeleteStatus status, string? error = null)
    {
        return new DockerLeftoverDeleteResult { Status = status, Error = error };
    }

    private static async Task<DockerLeftoverDeleteResult> DeleteIfLeftoverAsync(OwnerJudgment? verdict, Func<Task> delete)
    {
        if (verdict == null)
        {
            return Result(DockerLeftoverDeleteStatus.NotALeftover);
        }
        if (verdict.Verdict == OwnerVerdict.Alive)
        {
            return Result(DockerLeftoverDeleteStatus.StillAlive);
        }

        try
        {
            await delete();
            return Result(DockerLeftoverDeleteStatus.Deleted);
        }
        catch (Exception ex) when (ex is DockerContainerNotFoundException or DockerNetworkNotFoundException)
        {
            // Another reaper got there first.
            return Result(DockerLeftoverDeleteStatus.NotFound);
        }
        catch (DockerApiException ex)
        {
            // An operator is waiting on this one, so even what a sweep would shrug off as a race (a network another reaper is still emptying) is worth telling them.
            return Result(DockerLeftoverDeleteStatus.Failed, ex.Message);
        }
    }

    /// <summary>
    /// A container's verdict, or null when it isn't Ilmarinen's to judge. A container on a run's network belongs to that network: dead once the network is gone (it can never start again), and the network's business while it exists. Any other container is judged by its own owner labels, if it has any.
    /// </summary>
    private async Task<OwnerJudgment?> ClassifyContainerAsync(IDictionary<string, string>? labels, string? networkMode, Func<string, Task<bool>> networkExists, IOwnerEvidence evidence, CancellationToken cancellationToken)
    {
        if (networkMode != null && RunNetworkName.IsMatch(networkMode))
        {
            return await networkExists(networkMode) ? null : OwnerJudgment.Dead;
        }

        var claim = OwnerClaim.From(labels);
        return claim.Kind == OwnerClaimKind.None ? null : await OwnerJudge.JudgeAsync(claim, _self, evidence, cancellationToken);
    }

    /// <summary>An auto-tagged image's verdict, or null for a tag Ilmarinen didn't make up (a script's own). Dead once the network its tag names is gone; an older version's tag names no network, so it's a legacy leftover.</summary>
    private static async Task<OwnerJudgment?> ClassifyBuildTagAsync(string tag, Func<string, Task<bool>> networkExists)
    {
        if (BuildTag.Match(tag) is { Success: true } match)
        {
            return await networkExists($"{RunNetworkPrefix}{match.Groups[1].Value}") ? OwnerJudgment.Alive : OwnerJudgment.Dead;
        }
        return LegacyBuildTag.IsMatch(tag) ? OwnerJudgment.Unknown(DockerLeftoverReason.Legacy) : null;
    }

    private async Task<bool> NetworkExistsAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await _client.Networks.InspectNetworkAsync(name, cancellationToken);
            return true;
        }
        catch (DockerNetworkNotFoundException)
        {
            return false;
        }
    }

    private async Task<IList<ImagesListResponse>> ListBuildImagesAsync(string? reference, CancellationToken cancellationToken)
    {
        return await _client.Images.ListImagesAsync(new ImagesListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["reference"] = new Dictionary<string, bool> { [reference ?? $"{BuildRepository}:*"] = true }
            }
        }, cancellationToken);
    }

    /// <summary>Removes the auto-tagged images a run built: what PipelineRunner calls as the run ends.</summary>
    internal async Task RemoveBuildImagesOfAsync(string networkName, CancellationToken cancellationToken)
    {
        foreach (var image in await ListBuildImagesAsync(BuildTagFilterFor(networkName), cancellationToken))
        {
            foreach (var tag in image.RepoTags ?? [])
            {
                if (BuildTag.IsMatch(tag))
                {
                    await RemoveImageTagAsync(tag, cancellationToken);
                }
            }
        }
    }

    private async Task<bool> RemoveContainerAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await RemoveContainerOrThrowAsync(id, cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsExpectedRace(ex))
        {
            // Another reaper, or the run's own teardown, is removing it too.
            return false;
        }
        catch (DockerApiException ex)
        {
            _warn($"Failed to remove container {id[..12]}: {ex.Message}");
            return false;
        }
    }

    private async Task RemoveContainerOrThrowAsync(string id, CancellationToken cancellationToken)
    {
        // Force, since a dead owner's container may still be running; with its volumes, or a service's anonymous volume outlives it.
        await _client.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, cancellationToken);
    }

    /// <summary>Whether the network went, and if not but it is still there after what looked like a race, the daemon's reason, for the report: a network another reaper is emptying and one that is stuck look the same from here, and only the stuck one keeps turning up.</summary>
    private async Task<(bool Removed, string? StuckReason)> RemoveNetworkAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await RemoveNetworkOrThrowAsync(name, cancellationToken);
            return (true, null);
        }
        catch (Exception ex) when (IsExpectedRace(ex))
        {
            return (false, await NetworkExistsAsync(name, cancellationToken) ? ex.Message : null);
        }
        catch (DockerApiException ex)
        {
            _warn($"Failed to remove network {name}: {ex.Message}");
            return (false, null);
        }
    }

    /// <summary>Removes a run's network with whatever is on it.</summary>
    internal async Task RemoveNetworkOrThrowAsync(string name, CancellationToken cancellationToken)
    {
        await RemoveNetworkMembersAsync(name, cancellationToken);
        await _client.Networks.DeleteNetworkAsync(name, cancellationToken);
    }

    /// <summary>
    /// Clears a run's network. Its own containers (network mode = the network) are removed, whether running, exited or never started: the network's endpoint list shows only running ones, so they're found with the network filter, which also lists never-started containers. A container that merely connected to it, like a worker in Docker-in-Docker, is only disconnected, since its life isn't the run's.
    /// </summary>
    internal async Task RemoveNetworkMembersAsync(string name, CancellationToken cancellationToken)
    {
        var members = await _client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["network"] = new Dictionary<string, bool> { [name] = true }
            }
        }, cancellationToken);

        foreach (var member in members)
        {
            if (member.HostConfig?.NetworkMode == name)
            {
                await RemoveContainerAsync(member.ID, cancellationToken);
            }
            else
            {
                try
                {
                    await _client.Networks.DisconnectNetworkAsync(name, new NetworkDisconnectParameters { Container = member.ID, Force = true }, cancellationToken);
                }
                catch (Exception ex) when (IsExpectedRace(ex))
                {
                    // Already off it, or already gone.
                }
                catch (DockerApiException)
                {
                    // Another reaper disconnecting it first is reported as a server error rather than a not-found; anything else is a real failure.
                    if (await IsConnectedAsync(name, member.ID, cancellationToken))
                    {
                        throw;
                    }
                }
            }
        }
    }

    private async Task<bool> IsConnectedAsync(string network, string containerId, CancellationToken cancellationToken)
    {
        try
        {
            var inspect = await _client.Networks.InspectNetworkAsync(network, cancellationToken);
            return inspect.Containers?.ContainsKey(containerId) == true;
        }
        catch (DockerNetworkNotFoundException)
        {
            return false;
        }
    }

    private async Task<DockerLeftoverDeleteStatus> RemoveImageTagAsync(string tag, CancellationToken cancellationToken)
    {
        try
        {
            // Not forced: an image a container still uses, even a stopped one, stays. Its untagged parents stay too, which keeps a classic builder's layer cache; once they dangle a day, the worker's pruner takes them.
            await _client.Images.DeleteImageAsync(tag, new ImageDeleteParameters { Force = false, NoPrune = true }, cancellationToken);
            return DockerLeftoverDeleteStatus.Deleted;
        }
        catch (DockerImageNotFoundException)
        {
            // Another reaper, or the run's own teardown, untagged it first.
            return DockerLeftoverDeleteStatus.NotFound;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // In use by a container; whoever removes that container frees it for the next sweep.
            return DockerLeftoverDeleteStatus.InUse;
        }
    }

    /// <summary>What concurrent reapers (and a run's own teardown) do to each other: the object is already gone, already being removed, or a network still has the endpoints another reaper is busy removing. Expected, so dropped quietly at each site.</summary>
    internal static bool IsExpectedRace(Exception ex)
    {
        return ex is DockerContainerNotFoundException or DockerNetworkNotFoundException or DockerImageNotFoundException
            || ex is DockerApiException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Forbidden };
    }

    /// <summary>Owner evidence from this daemon and this process's /proc, with each container inspected once per sweep.</summary>
    private sealed class DaemonEvidence : IOwnerEvidence
    {
        private readonly DockerClient _client;
        private readonly Dictionary<string, OwnerContainerState?> _containers = new();

        public DaemonEvidence(DockerClient client)
        {
            _client = client;
        }

        public async Task<OwnerContainerState?> ContainerAsync(string containerId, CancellationToken cancellationToken)
        {
            if (_containers.TryGetValue(containerId, out var cached))
            {
                return cached;
            }

            OwnerContainerState? state;
            try
            {
                var inspect = await _client.Containers.InspectContainerAsync(containerId, cancellationToken);
                // A name resolves too; a label holds an ID, so anything else is not that container.
                state = inspect.ID == containerId ? new OwnerContainerState(inspect.State.Running, inspect.State.StartedAt) : null;
            }
            catch (DockerContainerNotFoundException)
            {
                state = null;
            }
            _containers[containerId] = state;
            return state;
        }

        public ProcessPresence ProbeProcess(int pid)
        {
            return LinuxInterop.ProbeProcess(pid);
        }

        public long? ProcessStartTicks(int pid)
        {
            return LinuxInterop.GetProcessStartTicks(pid);
        }
    }
}
