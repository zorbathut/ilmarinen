using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using System.Globalization;
using System;

namespace Ilmarinen.Server.Components;

public static class DisplayFormat
{
    public static string Size(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} GB", bytes / (1024.0 * 1024.0 * 1024.0));
        }
        if (bytes >= 1024 * 1024)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", bytes / (1024.0 * 1024.0));
        }
        if (bytes >= 1024)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / 1024.0);
        }
        return $"{bytes} B";
    }

    /// <summary>What a run worked in, as the job page shows it.</summary>
    public static string Workspace(JobDiskUse disk)
    {
        return disk.WorkspaceKind switch
        {
            WorkspaceKind.Named => disk.WorkspaceFresh ? $"{disk.WorkspaceName} (made by this run)" : $"{disk.WorkspaceName} (reused)",
            WorkspaceKind.Ephemeral => "ephemeral checkout",
            _ => "unknown: the run ended before its script said"
        };
    }

    /// <summary>A heavy minute, as the job page shows it: the machine's, never the job's own, since other work on it counts too.</summary>
    public static string MemoryStall(MemoryStall minute)
    {
        var step = minute.Step != null ? $", step {minute.Step}" : "";
        var shared = minute.SharedWithOtherJobs == true ? "; another job was running on it" : "";
        return string.Create(CultureInfo.InvariantCulture, $"machine stalled for want of memory {minute.Percent:0}% of its worst minute (to {minute.End.UtcDateTime:HH:mm} UTC{step}{shared})");
    }

    /// <summary>A lost job's last minute. The last one reported, not lived: a worker cut off from the server may have gone on for a while.</summary>
    public static string LastMemoryStall(MemoryStall minute)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{minute.Percent:0}% in the last minute its worker reported (to {minute.End.UtcDateTime:HH:mm} UTC), which may be why it was lost");
    }

    public static string Duration(TimeSpan duration)
    {
        if (duration.TotalMinutes < 1)
        {
            return $"{duration.Seconds}s";
        }
        if (duration.TotalHours < 1)
        {
            return $"{duration.Minutes}m {duration.Seconds}s";
        }
        return $"{(int)duration.TotalHours}h {duration.Minutes}m";
    }

    /// <summary>
    /// How long a job has run: up to <paramref name="now"/> while it's running, up to its completion once it's done.
    /// </summary>
    public static string JobElapsed(JobInfo job, DateTime now)
    {
        if (job.StartedAt == null)
        {
            return "---";
        }
        return Duration((job.CompletedAt ?? now) - job.StartedAt.Value);
    }

    /// <summary>
    /// A job's elapsed time, followed by how long it's expected to take while it's still running and there's an estimate for it.
    /// </summary>
    public static string JobProgress(JobInfo job, TimeSpan? estimate, DateTime now)
    {
        var elapsed = JobElapsed(job, now);
        if (estimate == null || job.CompletedAt != null)
        {
            return elapsed;
        }
        return $"{elapsed} / ~{Duration(estimate.Value)}";
    }

    /// <summary>
    /// A size that is measured in the background: <paramref name="bytes"/> is null both before the measurement arrives and when it failed, and the two should read differently.
    /// </summary>
    public static string MeasuredSize(bool measured, long? bytes)
    {
        if (!measured)
        {
            return "measuring…";
        }
        if (bytes == null)
        {
            return "unknown";
        }
        return Size(bytes.Value);
    }

    /// <summary>
    /// How long before <paramref name="now"/> something happened, coarsely. A time in the future (the worker's clock ahead of the server's) reads as now.
    /// </summary>
    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var age = now - when;
        if (age < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }
        if (age < TimeSpan.FromHours(1))
        {
            return $"{(int)age.TotalMinutes}m ago";
        }
        if (age < TimeSpan.FromDays(1))
        {
            return $"{(int)age.TotalHours}h ago";
        }
        return $"{(int)age.TotalDays}d ago";
    }

    /// <summary>
    /// A stored (UTC) cron schedule as the viewer reads it: in their time zone once the browser has said what it is, and marked as UTC until then. An unparseable expression shows as stored.
    /// </summary>
    public static string LocalCron(string utcCron, TimeZoneInfo? viewerZone)
    {
        if (viewerZone == null)
        {
            return $"{utcCron} (UTC)";
        }
        return CronTimezoneHelper.UtcToLocal(utcCron, viewerZone) ?? utcCron;
    }

    /// <summary>A GitHub repository URL as its owner/name; any other URL as given.</summary>
    public static string ShortRepoUrl(string url)
    {
        if (url.StartsWith("https://github.com/"))
        {
            return url.Replace("https://github.com/", "");
        }
        if (url.StartsWith("git@github.com:"))
        {
            return url.Replace("git@github.com:", "").Replace(".git", "");
        }
        return url;
    }
}
