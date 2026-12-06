using Docker.DotNet;
using Ilmarinen.Protocol;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Docker;

/// <summary>
/// The process that makes a Docker object, as the object's owner labels record it, so that any later Ilmarinen process sharing the daemon can tell whether the owner is still alive. A PID is only meaningful in its own PID namespace, and only with the process's start time; a container ID is meaningful to anyone on the daemon, and its StartedAt tells one incarnation of the container from the next. See CLAUDE.md "Docker cleanup".
/// </summary>
public sealed record ResourceOwner(string PidNamespace, int Pid, long StartTicks, string? ContainerId, string? ContainerStartedAt)
{
    /// <summary>This process, or null off Linux, where there's no PID namespace to name. The container is recorded only when the ID /proc/self/mountinfo names inspects on this daemon as exactly that container: one on another daemon (Docker-in-Docker against a sidecar) would read as gone and make everything this process owns look dead.</summary>
    public static async Task<ResourceOwner?> DetectAsync(DockerClient client, CancellationToken cancellationToken)
    {
        var pidNamespace = LinuxInterop.GetPidNamespaceId();
        if (pidNamespace == null)
        {
            return null;
        }

        var pid = Environment.ProcessId;
        var startTicks = LinuxInterop.GetProcessStartTicks(pid) ?? throw new InvalidOperationException($"Can't read this process's own start time from /proc/{pid}/stat");

        var containerId = LinuxInterop.GetOwnContainerId();
        string? startedAt = null;
        if (containerId != null)
        {
            try
            {
                var inspect = await client.Containers.InspectContainerAsync(containerId, cancellationToken);
                if (inspect.ID == containerId)
                {
                    startedAt = inspect.State.StartedAt;
                }
                else
                {
                    containerId = null;
                }
            }
            catch (DockerContainerNotFoundException)
            {
                // In a container, but not one this daemon runs: nothing on this daemon can check it, so the process alone stands for the owner.
                containerId = null;
            }
        }

        return new ResourceOwner(pidNamespace, pid, startTicks, containerId, startedAt);
    }

    /// <summary>The labels to put on what this process makes. Every key is written, empty when it doesn't apply, so a label set is always whole.</summary>
    public Dictionary<string, string> Labels()
    {
        return new Dictionary<string, string>
        {
            [OwnerLabels.Version] = OwnerLabels.CurrentVersion,
            [OwnerLabels.PidNamespace] = PidNamespace,
            [OwnerLabels.Pid] = Pid.ToString(CultureInfo.InvariantCulture),
            [OwnerLabels.Start] = StartTicks.ToString(CultureInfo.InvariantCulture),
            [OwnerLabels.Container] = ContainerId ?? "",
            [OwnerLabels.ContainerStarted] = ContainerStartedAt ?? ""
        };
    }

    public DockerOwnerInfo ToInfo()
    {
        return new DockerOwnerInfo { PidNamespace = PidNamespace, Pid = Pid, StartTicks = StartTicks, ContainerId = ContainerId };
    }
}

public static class OwnerLabels
{
    public const string Version = "ilmarinen.owner.v";
    public const string PidNamespace = "ilmarinen.owner.pidns";
    public const string Pid = "ilmarinen.owner.pid";
    public const string Start = "ilmarinen.owner.start";
    public const string Container = "ilmarinen.owner.container";
    public const string ContainerStarted = "ilmarinen.owner.container.started";

    public const string CurrentVersion = "1";

    /// <summary>What older versions labelled with: "{prefix}.pid" and "{prefix}.pidns". Still written today by workers on protocol v2 and by test runs on older branches, so a live run can carry them.</summary>
    internal static readonly string[] LegacyPrefixes = ["ilmarinen.test", "ilmarinen.diagnostic"];
}

public enum OwnerClaimKind
{
    /// <summary>No owner labels: not something any Ilmarinen labelled.</summary>
    None,
    Current,
    Legacy,
    NewerSchema
}

/// <summary>What an object's labels say about its owner.</summary>
public sealed record OwnerClaim(OwnerClaimKind Kind, string? PidNamespace, int Pid, long? StartTicks, string? ContainerId, string? ContainerStartedAt)
{
    private static readonly OwnerClaim NoneClaim = new(OwnerClaimKind.None, null, 0, null, null, null);

    public static OwnerClaim From(IDictionary<string, string>? labels)
    {
        if (labels == null)
        {
            return NoneClaim;
        }

        if (labels.TryGetValue(OwnerLabels.Version, out var version))
        {
            if (version != OwnerLabels.CurrentVersion)
            {
                return new OwnerClaim(OwnerClaimKind.NewerSchema, null, 0, null, null, null);
            }

            // Garbled labels are nobody's: only a hand-made object could carry them, and nothing about it can be judged.
            if (!labels.TryGetValue(OwnerLabels.PidNamespace, out var pidNamespace) || pidNamespace.Length == 0
                || !labels.TryGetValue(OwnerLabels.Pid, out var pidText) || !int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || !labels.TryGetValue(OwnerLabels.Start, out var startText) || !long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            {
                return NoneClaim;
            }

            var container = Label(labels, OwnerLabels.Container);
            var started = Label(labels, OwnerLabels.ContainerStarted);
            return new OwnerClaim(OwnerClaimKind.Current, pidNamespace, pid, start, string.IsNullOrEmpty(container) ? null : container, string.IsNullOrEmpty(started) ? null : started);
        }

        foreach (var prefix in OwnerLabels.LegacyPrefixes)
        {
            if (labels.TryGetValue($"{prefix}.pid", out var pidText) && int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                // A legacy label without a namespace names a PID nobody can place; it can still be listed.
                return new OwnerClaim(OwnerClaimKind.Legacy, Label(labels, $"{prefix}.pidns"), pid, null, null, null);
            }
        }

        return NoneClaim;
    }

    private static string? Label(IDictionary<string, string> labels, string key)
    {
        return labels.TryGetValue(key, out var value) ? value : null;
    }

    public DockerOwnerInfo? ToInfo()
    {
        return PidNamespace == null ? null : new DockerOwnerInfo { PidNamespace = PidNamespace, Pid = Pid, StartTicks = StartTicks, ContainerId = ContainerId };
    }
}

public enum OwnerVerdict
{
    Alive,
    Dead,
    Unknown
}

/// <summary>The verdict on an owner, and for an Unknown one, why it couldn't be judged.</summary>
public sealed record OwnerJudgment(OwnerVerdict Verdict, DockerLeftoverReason? Reason)
{
    public static readonly OwnerJudgment Alive = new(OwnerVerdict.Alive, null);
    public static readonly OwnerJudgment Dead = new(OwnerVerdict.Dead, null);

    public static OwnerJudgment Unknown(DockerLeftoverReason reason)
    {
        return new OwnerJudgment(OwnerVerdict.Unknown, reason);
    }
}

/// <summary>A container as an owner check needs it: whether it runs, and which incarnation it is.</summary>
public sealed record OwnerContainerState(bool Running, string StartedAt);

/// <summary>What an owner judgment asks of the world; the reaper answers from the daemon and /proc, tests from a table.</summary>
public interface IOwnerEvidence
{
    /// <summary>Null when the daemon has no such container.</summary>
    Task<OwnerContainerState?> ContainerAsync(string containerId, CancellationToken cancellationToken);

    /// <summary>In the caller's own PID namespace.</summary>
    ProcessPresence ProbeProcess(int pid);

    /// <summary>Null when the process's stat can't be read, though it may exist.</summary>
    long? ProcessStartTicks(int pid);
}

public static class OwnerJudge
{
    /// <summary>
    /// Whether a claimed owner is provably dead, provably alive, or neither. Only proof counts: an owner nobody here can check is Unknown, never Dead, so a process in another PID namespace (an <c>ilmarinen run</c> on the host, seen from a worker in a container) keeps what it made. A legacy label is only ever evidence of life, never of death. See CLAUDE.md "Docker cleanup".
    /// </summary>
    public static async Task<OwnerJudgment> JudgeAsync(OwnerClaim claim, ResourceOwner? self, IOwnerEvidence evidence, CancellationToken cancellationToken)
    {
        switch (claim.Kind)
        {
            case OwnerClaimKind.NewerSchema:
                return OwnerJudgment.Unknown(DockerLeftoverReason.NewerSchema);

            case OwnerClaimKind.Legacy:
                return self != null && claim.PidNamespace == self.PidNamespace && evidence.ProbeProcess(claim.Pid) == ProcessPresence.Present
                    ? OwnerJudgment.Alive
                    : OwnerJudgment.Unknown(DockerLeftoverReason.Legacy);

            case OwnerClaimKind.Current:
                // A container that is gone, stopped, or started again since took every process in it down with it.
                if (claim.ContainerId != null)
                {
                    var container = await evidence.ContainerAsync(claim.ContainerId, cancellationToken);
                    if (container == null || !container.Running || IsAnotherIncarnation(container.StartedAt, claim.ContainerStartedAt))
                    {
                        return OwnerJudgment.Dead;
                    }
                }

                if (self != null && claim.PidNamespace == self.PidNamespace)
                {
                    if (evidence.ProbeProcess(claim.Pid) == ProcessPresence.Gone)
                    {
                        return OwnerJudgment.Dead;
                    }

                    // Unreadable (another user's process under hidepid) proves nothing either way, and so counts as alive.
                    var start = evidence.ProcessStartTicks(claim.Pid);
                    return start != null && start != claim.StartTicks ? OwnerJudgment.Dead : OwnerJudgment.Alive;
                }

                // The owner's container is running as the same incarnation, so whatever reaps for it runs in there: a worker that restarts in its container judges its predecessor's objects itself.
                return claim.ContainerId != null ? OwnerJudgment.Alive : OwnerJudgment.Unknown(DockerLeftoverReason.UnknownOwner);

            default:
                throw new ArgumentOutOfRangeException(nameof(claim), claim.Kind, "An object without owner labels has no owner to judge");
        }
    }

    /// <summary>Compared as instants, not text: a daemon upgraded under live-restore may format the same start time differently, and reading that as a restart would condemn everything live in the container. A time that won't parse proves nothing.</summary>
    private static bool IsAnotherIncarnation(string current, string? labelled)
    {
        return DateTimeOffset.TryParse(current, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var currentStart)
            && DateTimeOffset.TryParse(labelled, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var labelledStart)
            && currentStart != labelledStart;
    }
}
