using Ilmarinen.Docker;
using Ilmarinen.Protocol;
using NUnit.Framework;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class OwnerJudgeTests
{
    private const string OwnNamespace = "boot/pid:[4026531836]";
    private const string OtherNamespace = "boot/pid:[4026532850]";
    private const string Container = "c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00";
    private const string StartedAt = "2026-12-01T10:00:00.000000000Z";

    private static readonly ResourceOwner Self = new(OwnNamespace, 100, 5000, null, null);

    [Test]
    public async Task Current_OwnerContainerGone_IsDead()
    {
        var evidence = new Evidence();

        Assert.That(await JudgeAsync(Current(OtherNamespace, container: Container), evidence), Is.EqualTo(OwnerJudgment.Dead));
    }

    [Test]
    public async Task Current_OwnerContainerStopped_IsDead()
    {
        var evidence = new Evidence { Containers = { [Container] = new OwnerContainerState(false, StartedAt) } };

        Assert.That(await JudgeAsync(Current(OtherNamespace, container: Container), evidence), Is.EqualTo(OwnerJudgment.Dead));
    }

    [Test]
    public async Task Current_OwnerContainerRestartedSince_IsDead()
    {
        var evidence = new Evidence { Containers = { [Container] = new OwnerContainerState(true, "2026-12-02T10:00:00.000000000Z") } };

        Assert.That(await JudgeAsync(Current(OtherNamespace, container: Container), evidence), Is.EqualTo(OwnerJudgment.Dead));
    }

    // A daemon upgraded under live-restore may write the same instant differently; that isn't a restart.
    [Test]
    public async Task Current_OwnerContainerStartedAtFormattedDifferently_IsTheSameIncarnation()
    {
        var evidence = new Evidence { Containers = { [Container] = new OwnerContainerState(true, "2026-12-01T10:00:00Z") } };

        Assert.That(await JudgeAsync(Current(OtherNamespace, container: Container), evidence), Is.EqualTo(OwnerJudgment.Alive));
    }

    // Whatever reaps for the owner runs in that container, and judges the process there.
    [Test]
    public async Task Current_OwnerContainerTheSameIncarnation_FromOutsideIt_IsAlive()
    {
        var evidence = new Evidence { Containers = { [Container] = new OwnerContainerState(true, StartedAt) } };

        Assert.That(await JudgeAsync(Current(OtherNamespace, container: Container), evidence), Is.EqualTo(OwnerJudgment.Alive));
    }

    [Test]
    public async Task Current_OwnerContainerTheSameIncarnation_FromInsideIt_ProcessGone_IsDead()
    {
        var evidence = new Evidence { Containers = { [Container] = new OwnerContainerState(true, StartedAt) } };

        Assert.That(await JudgeAsync(Current(OwnNamespace, container: Container), evidence), Is.EqualTo(OwnerJudgment.Dead));
    }

    [Test]
    public async Task Current_OurNamespace_ProcessGone_IsDead()
    {
        Assert.That(await JudgeAsync(Current(OwnNamespace), new Evidence()), Is.EqualTo(OwnerJudgment.Dead));
    }

    [Test]
    public async Task Current_OurNamespace_ProcessAlive_IsAlive()
    {
        var evidence = new Evidence { Processes = { [4242] = 7777 } };

        Assert.That(await JudgeAsync(Current(OwnNamespace), evidence), Is.EqualTo(OwnerJudgment.Alive));
    }

    [Test]
    public async Task Current_OurNamespace_PidReusedByAnotherProcess_IsDead()
    {
        var evidence = new Evidence { Processes = { [4242] = 9999 } };

        Assert.That(await JudgeAsync(Current(OwnNamespace), evidence), Is.EqualTo(OwnerJudgment.Dead));
    }

    // Another user's process under hidepid: kill(pid, 0) says EPERM, and its stat can't be read.
    [Test]
    public async Task Current_OurNamespace_ProcessPresentButUnreadable_IsAlive()
    {
        var evidence = new Evidence { Processes = { [4242] = null } };

        Assert.That(await JudgeAsync(Current(OwnNamespace), evidence), Is.EqualTo(OwnerJudgment.Alive));
    }

    // The worker in a container seeing an ilmarinen run on the host: its PID says nothing from here.
    [TestCase(OtherNamespace)]
    [TestCase("other-boot/pid:[4026531836]")]
    public async Task Current_AnotherNamespace_NoContainer_IsUnknown(string pidNamespace)
    {
        Assert.That(await JudgeAsync(Current(pidNamespace), new Evidence()), Is.EqualTo(OwnerJudgment.Unknown(DockerLeftoverReason.UnknownOwner)));
    }

    [Test]
    public async Task Current_NoSelf_NoContainer_IsUnknown()
    {
        var verdict = await OwnerJudge.JudgeAsync(Current(OwnNamespace), null, new Evidence(), CancellationToken.None);

        Assert.That(verdict, Is.EqualTo(OwnerJudgment.Unknown(DockerLeftoverReason.UnknownOwner)));
    }

    [Test]
    public async Task Legacy_OurNamespace_ProcessAlive_IsAlive()
    {
        var evidence = new Evidence { Processes = { [4242] = 7777 } };

        Assert.That(await JudgeAsync(Legacy(OwnNamespace), evidence), Is.EqualTo(OwnerJudgment.Alive));
    }

    // A legacy label is only evidence of life: a v2 worker writes it on its live runs today, and its PID may be in another namespace.
    [TestCase(OwnNamespace)]
    [TestCase(OtherNamespace)]
    [TestCase(null)]
    public async Task Legacy_NotProvablyAlive_IsUnknownNeverDead(string? pidNamespace)
    {
        Assert.That(await JudgeAsync(Legacy(pidNamespace), new Evidence()), Is.EqualTo(OwnerJudgment.Unknown(DockerLeftoverReason.Legacy)));
    }

    [Test]
    public async Task NewerSchema_IsUnknown()
    {
        var claim = OwnerClaim.From(new Dictionary<string, string> { [OwnerLabels.Version] = "2", [OwnerLabels.PidNamespace] = OwnNamespace, [OwnerLabels.Pid] = "4242" });

        Assert.That(await JudgeAsync(claim, new Evidence()), Is.EqualTo(OwnerJudgment.Unknown(DockerLeftoverReason.NewerSchema)));
    }

    [Test]
    public void From_TheLabelsAnOwnerWrites_ReadBackAsThatOwner()
    {
        var owner = new ResourceOwner(OwnNamespace, 4242, 7777, Container, StartedAt);

        var claim = OwnerClaim.From(owner.Labels());

        Assert.That(claim, Is.EqualTo(new OwnerClaim(OwnerClaimKind.Current, OwnNamespace, 4242, 7777, Container, StartedAt)));
    }

    [Test]
    public void From_AnOwnerOutsideAContainer_ReadsBackWithNoContainer()
    {
        var owner = new ResourceOwner(OwnNamespace, 4242, 7777, null, null);

        var claim = OwnerClaim.From(owner.Labels());

        Assert.That((claim.Kind, claim.ContainerId, claim.ContainerStartedAt), Is.EqualTo((OwnerClaimKind.Current, (string?)null, (string?)null)));
    }

    [TestCase("ilmarinen.test")]
    [TestCase("ilmarinen.diagnostic")]
    public void From_LegacyLabels_AreLegacy(string prefix)
    {
        var claim = OwnerClaim.From(new Dictionary<string, string> { [$"{prefix}.pid"] = "957", [$"{prefix}.pidns"] = OtherNamespace });

        Assert.That((claim.Kind, claim.Pid, claim.PidNamespace), Is.EqualTo((OwnerClaimKind.Legacy, 957, (string?)OtherNamespace)));
    }

    [Test]
    public void From_GarbledCurrentLabels_AreNobodys()
    {
        var labels = new ResourceOwner(OwnNamespace, 4242, 7777, null, null).Labels();
        labels[OwnerLabels.Pid] = "not-a-pid";

        Assert.That(OwnerClaim.From(labels).Kind, Is.EqualTo(OwnerClaimKind.None));
    }

    [Test]
    public void From_NoOwnerLabels_IsNone()
    {
        Assert.That(OwnerClaim.From(new Dictionary<string, string> { ["com.docker.compose.project"] = "x" }).Kind, Is.EqualTo(OwnerClaimKind.None));
    }

    private static OwnerClaim Current(string pidNamespace, string? container = null)
    {
        return OwnerClaim.From(new ResourceOwner(pidNamespace, 4242, 7777, container, container != null ? StartedAt : null).Labels());
    }

    private static OwnerClaim Legacy(string? pidNamespace)
    {
        var labels = new Dictionary<string, string> { ["ilmarinen.test.pid"] = "4242" };
        if (pidNamespace != null)
        {
            labels["ilmarinen.test.pidns"] = pidNamespace;
        }
        return OwnerClaim.From(labels);
    }

    private static Task<OwnerJudgment> JudgeAsync(OwnerClaim claim, Evidence evidence)
    {
        return OwnerJudge.JudgeAsync(claim, Self, evidence, CancellationToken.None);
    }

    /// <summary>A world of containers and processes: a process listed with a null start time is present but unreadable; one not listed is gone.</summary>
    private sealed class Evidence : IOwnerEvidence
    {
        public Dictionary<string, OwnerContainerState> Containers { get; } = new();
        public Dictionary<int, long?> Processes { get; } = new();

        public Task<OwnerContainerState?> ContainerAsync(string containerId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Containers.TryGetValue(containerId, out var state) ? state : null);
        }

        public ProcessPresence ProbeProcess(int pid)
        {
            return Processes.ContainsKey(pid) ? ProcessPresence.Present : ProcessPresence.Gone;
        }

        public long? ProcessStartTicks(int pid)
        {
            return Processes.TryGetValue(pid, out var start) ? start : null;
        }
    }
}
