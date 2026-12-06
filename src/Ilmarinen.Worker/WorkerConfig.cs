using System.IO;
using System.Security.Cryptography;
using System;

namespace Ilmarinen.Worker;

public class WorkerConfig
{
    /// <summary>
    /// How long a stopping worker gets to cancel its job, tear down its containers and report the result before the
    /// host stops waiting and the containers are orphaned.
    ///
    /// It has to fit inside every grace period upstream, because the shortest one wins: the launcher SIGKILLs the
    /// worker 25s after forwarding SIGTERM, and the deployments give Docker 30s (worker compose) and 40s (launcher
    /// compose) before it does the same. Raising this means raising those in the same commit.
    /// </summary>
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// SignalR hub URL (worker port, typically 8081).
    /// </summary>
    public required string ServerUrl { get; init; }

    /// <summary>
    /// Combined worker key: {name}:{guid}:{workerPrivBase64}:{serverPubBase64}
    /// Set via ILMARINEN_WORKER_KEY environment variable.
    /// The name is for human readability; the GUID is the actual identity.
    /// </summary>
    public required string WorkerKey { get; init; }
    public string WorkspacePath { get; init; } = GetDefaultWorkspacePath();

    /// <summary>
    /// Least time between two measurements of workspace disk usage. Each walks every workspace, so a run of short jobs shouldn't trigger one apiece.
    /// </summary>
    public TimeSpan WorkspaceUsageInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often a running job's resource use is sampled; zero turns sampling off. Set via ILMARINEN_METRICS_INTERVAL_SECONDS.
    /// </summary>
    public TimeSpan MetricsInterval { get; init; } = DefaultMetricsInterval;

    public static readonly TimeSpan DefaultMetricsInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long after the last keyboard or mouse input the machine counts as unattended, and the worker takes jobs again. Set via ILMARINEN_IN_USE_IDLE_MINUTES.
    /// </summary>
    public TimeSpan InUseIdleTime { get; init; } = DefaultInUseIdleTime;

    public static readonly TimeSpan DefaultInUseIdleTime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Disk space the worker keeps free on its workspace filesystem: the server sends it no job that would need it to go lower, and a running job that takes free space below it is stopped. Set via ILMARINEN_MIN_FREE_GB.
    /// </summary>
    public long MinFreeBytes { get; init; } = DefaultMinFreeBytes;

    public const long DefaultMinFreeBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>How often the worker sweeps its Docker daemon for what dead runs left. See CLAUDE.md "Docker cleanup".</summary>
    public TimeSpan DockerSweepInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Whether the Docker sweep also removes dangling images (no tag, no digest) once they've been dangling for a day. They include other projects' on a shared host, so this can be turned off. Set via ILMARINEN_PRUNE_DANGLING_IMAGES.
    /// </summary>
    public bool PruneDanglingImages { get; init; } = DefaultPruneDanglingImages;

    public const bool DefaultPruneDanglingImages = true;

    /// <summary>How often free disk space is reported while nothing else would report it.</summary>
    public TimeSpan DiskSpaceInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Hash of the bundle this worker was launched from. Set via ILMARINEN_BUNDLE_HASH by the launcher; null means classic mode (no self-update behavior).
    /// </summary>
    public string? BundleHash { get; init; }

    public static string GetDefaultWorkspacePath()
    {
        var dataDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(dataDir))
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(dataDir, "ilmarinen", "workspaces");
    }


    /// <summary>
    /// Host-side path for Docker bind mounts. Auto-discovered at startup
    /// when running in Docker. Falls back to WorkspacePath when not containerized.
    /// </summary>
    public string HostWorkspacePath { get; set; } = "";

    /// <summary>
    /// Container ID of the worker when running in Docker-in-Docker.
    /// Used to connect the worker to job networks for AgentApiServer communication.
    /// Null when running outside of Docker.
    /// </summary>
    public string? WorkerContainerId { get; set; }

    public Guid GetWorkerId()
    {
        var parts = GetKeyParts();
        return Guid.Parse(parts.id);
    }

    public ECDsa GetWorkerPrivateKey()
    {
        var parts = GetKeyParts();
        var privateScalar = Convert.FromBase64String(parts.workerPriv);
        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privateScalar
        });
    }

    public ECDsa GetServerPublicKey()
    {
        var parts = GetKeyParts();
        var publicKeyBytes = Convert.FromBase64String(parts.serverPub);
        var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(publicKeyBytes, out _);
        return ecdsa;
    }

    private (string name, string id, string workerPriv, string serverPub) GetKeyParts()
    {
        var parts = WorkerKey.Split(':');
        if (parts.Length != 4)
            throw new InvalidOperationException(
                "ILMARINEN_WORKER_KEY is malformed. Expected format: {name}:{id}:{workerPrivBase64}:{serverPubBase64}");

        return (parts[0], parts[1], parts[2], parts[3]);
    }
}
