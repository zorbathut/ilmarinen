using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System;

namespace Ilmarinen.Docker;

/// <summary>
/// Helpers for Linux-specific process and file identity.
/// </summary>
internal static class LinuxInterop
{
    [DllImport("libc", SetLastError = true)]
    private static extern uint getuid();

    [DllImport("libc", SetLastError = true)]
    private static extern uint getgid();

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    private const int Esrch = 3;
    private const int Eperm = 1;

    /// <summary>
    /// Gets the user spec (UID:GID) for the current process on Linux.
    /// Returns null on non-Linux platforms (macOS Docker Desktop handles this automatically).
    /// </summary>
    public static string? GetUserSpec()
    {
        if (!OperatingSystem.IsLinux())
            return null;

        return $"{getuid()}:{getgid()}";
    }

    /// <summary>
    /// Identifies the current process's PID namespace, which a PID is only meaningful within, as the boot ID and namespace (e.g. "…/pid:[4026531836]"): namespace numbers alone repeat across machines and reboots. Returns null on non-Linux platforms or when /proc can't be read.
    /// </summary>
    public static string? GetPidNamespaceId()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        const string bootIdPath = "/proc/sys/kernel/random/boot_id";
        var pidNamespace = new FileInfo("/proc/self/ns/pid").LinkTarget;
        if (pidNamespace == null || !File.Exists(bootIdPath))
        {
            return null;
        }

        return $"{File.ReadAllText(bootIdPath).Trim()}/{pidNamespace}";
    }

    /// <summary>
    /// When the process started, in clock ticks since boot (field 22 of /proc/&lt;pid&gt;/stat). With the PID it names one process for good: a PID can be reused, a PID and start time can't. Null when the process is gone or its stat can't be read.
    /// </summary>
    public static long? GetProcessStartTicks(int pid)
    {
        string stat;
        try
        {
            stat = File.ReadAllText($"/proc/{pid}/stat");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone, or hidden from us; the caller tells which with ProbeProcess.
            return null;
        }
        return ParseStatStartTicks(stat);
    }

    /// <summary>The start time out of a /proc/&lt;pid&gt;/stat line. The command name in field 2 can hold spaces and parentheses, so fields are counted from its last closing parenthesis.</summary>
    internal static long? ParseStatStartTicks(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0)
        {
            return null;
        }

        // After ") " come fields 3 onwards, so the start time (field 22) is the 20th of them.
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 20 && long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ? ticks : null;
    }

    /// <summary>
    /// Whether a process with this PID exists in this PID namespace, by kill(pid, 0), which sends nothing. Asked of the kernel rather than /proc because /proc can hide other users' processes (hidepid), which would make a live process look gone.
    /// </summary>
    public static ProcessPresence ProbeProcess(int pid)
    {
        if (kill(pid, 0) == 0)
        {
            return ProcessPresence.Present;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno switch
        {
            Esrch => ProcessPresence.Gone,
            // It exists; it just isn't ours to signal.
            Eperm => ProcessPresence.Present,
            _ => throw new InvalidOperationException($"kill({pid}, 0) failed with errno {errno}")
        };
    }

    /// <summary>
    /// The full ID of the Docker container this process runs in, read from /proc/self/mountinfo: Docker bind-mounts /etc/hostname from the container's own directory, whose name is the ID. Null when not in a Docker container, or not on Linux. The hostname is no substitute: --hostname, or --network host, makes it name something else.
    /// </summary>
    public static string? GetOwnContainerId()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/mountinfo"))
        {
            return null;
        }
        return ParseContainerIdFromMountInfo(File.ReadAllText("/proc/self/mountinfo"));
    }

    private static readonly Regex HostnameMountRoot = new(@"/containers/([0-9a-f]{64})/hostname$");

    internal static string? ParseContainerIdFromMountInfo(string mountInfo)
    {
        foreach (var line in mountInfo.Split('\n'))
        {
            // Fields: mount ID, parent ID, major:minor, root, mount point, ...
            var fields = line.Split(' ');
            if (fields.Length > 4 && fields[4] == "/etc/hostname" && HostnameMountRoot.Match(fields[3]) is { Success: true } match)
            {
                return match.Groups[1].Value;
            }
        }
        return null;
    }

    /// <summary>
    /// Gets the group ID (GID) of the Docker socket on Linux.
    /// Returns null on non-Linux platforms or if the socket doesn't exist.
    /// </summary>
    public static uint? GetDockerSocketGid()
    {
        if (!OperatingSystem.IsLinux())
            return null;

        const string socketPath = "/var/run/docker.sock";
        if (!File.Exists(socketPath))
            return null;

        // Shelling out to stat avoids P/Invoking the libc stat family, whose symbol names and struct layouts vary by libc and architecture. Both coreutils and busybox stat support -c %g.
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "stat",
                ArgumentList = { "-c", "%g", socketPath },
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process == null)
            {
                Console.Error.WriteLine("Warning: could not start `stat` to determine the Docker socket GID; nested containers may lack socket access.");
                return null;
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            var stderr = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit();

            if (process.ExitCode == 0 && uint.TryParse(output, out var gid))
            {
                return gid;
            }

            Console.Error.WriteLine($"Warning: `stat -c %g {socketPath}` failed (exit {process.ExitCode}{(stderr.Length > 0 ? $": {stderr}" : "")}); nested containers may lack socket access.");
            return null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: could not determine the Docker socket GID ({ex.Message}); nested containers may lack socket access.");
            return null;
        }
    }
}

public enum ProcessPresence
{
    Gone,
    Present
}
