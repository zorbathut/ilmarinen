using Ilmarinen.Docker;
using NUnit.Framework;
using System.Diagnostics;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class LinuxInteropTests
{
    private const string ContainerId = "e45001a511539f5b66a4f18b6929a24be3bba988e69e07634b8237ed55f163e6";

    // The command name is free text: spaces and parentheses in it must not shift the fields after it.
    [TestCase("4242 (dotnet) S 1 4242 4242 0 -1 4194560 100 0 0 0 5 3 0 0 20 0 30 0 987654 1000 200")]
    [TestCase("4242 (my (weird) name) S 1 4242 4242 0 -1 4194560 100 0 0 0 5 3 0 0 20 0 30 0 987654 1000 200")]
    public void ParseStatStartTicks_ReadsField22(string stat)
    {
        Assert.That(LinuxInterop.ParseStatStartTicks(stat), Is.EqualTo(987654));
    }

    [Test]
    public void ParseStatStartTicks_Truncated_IsNull()
    {
        Assert.That(LinuxInterop.ParseStatStartTicks("4242 (dotnet) S 1"), Is.Null);
    }

    [TestCase("/var/lib/docker/containers/" + ContainerId + "/hostname")]
    [TestCase("/home/u/.local/share/docker/containers/" + ContainerId + "/hostname")]
    [TestCase("/containers/" + ContainerId + "/hostname")]
    public void ParseContainerIdFromMountInfo_HostnameFromAContainerDirectory_IsThatContainer(string root)
    {
        var mountInfo = $"4296 4287 259:2 {root} /etc/hostname rw,noatime - ext4 /dev/nvme0n1p2 rw\n4297 4287 259:2 /var/lib/docker/containers/{ContainerId}/hosts /etc/hosts rw,noatime - ext4 /dev/nvme0n1p2 rw\n";

        Assert.That(LinuxInterop.ParseContainerIdFromMountInfo(mountInfo), Is.EqualTo(ContainerId));
    }

    [Test]
    public void ParseContainerIdFromMountInfo_OnTheHost_IsNull()
    {
        var mountInfo = "22 1 259:2 / / rw,relatime shared:1 - ext4 /dev/nvme0n1p2 rw\n25 22 0:5 / /dev rw,nosuid shared:2 - devtmpfs devtmpfs rw\n";

        Assert.That(LinuxInterop.ParseContainerIdFromMountInfo(mountInfo), Is.Null);
    }

    // Another runtime's layout (podman's userdata) names no Docker container.
    [Test]
    public void ParseContainerIdFromMountInfo_HostnameFromElsewhere_IsNull()
    {
        var mountInfo = $"300 290 0:44 /overlay-containers/{ContainerId}/userdata/hostname /etc/hostname rw - tmpfs tmpfs rw\n";

        Assert.That(LinuxInterop.ParseContainerIdFromMountInfo(mountInfo), Is.Null);
    }

    [Test]
    public void GetPidNamespaceId_OnLinux_CombinesBootIdAndNamespace()
    {
        Assume.That(OperatingSystem.IsLinux());

        Assert.That(LinuxInterop.GetPidNamespaceId(), Does.Match(@"^[0-9a-f-]{36}/pid:\[\d+\]$"));
    }

    [Test]
    public void ProbeProcess_ThisProcess_IsPresent_WithItsStartTime()
    {
        Assume.That(OperatingSystem.IsLinux());

        Assert.Multiple(() =>
        {
            Assert.That(LinuxInterop.ProbeProcess(Environment.ProcessId), Is.EqualTo(ProcessPresence.Present));
            Assert.That(LinuxInterop.GetProcessStartTicks(Environment.ProcessId), Is.GreaterThan(0));
        });
    }

    [Test]
    public void ProbeProcess_AnExitedChild_IsGone()
    {
        Assume.That(OperatingSystem.IsLinux());
        using var child = Process.Start("true")!;
        var pid = child.Id;
        child.WaitForExit();

        Assert.That(LinuxInterop.ProbeProcess(pid), Is.EqualTo(ProcessPresence.Gone));
    }
}
