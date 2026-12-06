using Docker.DotNet.Models;
using Docker.DotNet;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Ilmarinen.IntegrationTests.Fixtures;

/// <summary>
/// Simple PostgreSQL container helper using Docker.DotNet directly.
/// </summary>
public class TestPostgresContainer : IAsyncDisposable
{
    private const string PostgresImage = "postgres:16-alpine";

    private readonly DockerClient _client;
    private string? _containerId;

    public string Database { get; }
    public string Username { get; }
    public string Password { get; }
    public int Port { get; private set; }

    public string ConnectionString =>
        $"Host=localhost;Port={Port};Database={Database};Username={Username};Password={Password}";

    public TestPostgresContainer(
        string database = "ilmarinen_test",
        string username = "test",
        string password = "test")
    {
        Database = database;
        Username = username;
        Password = password;
        _client = CreateDockerClient();
    }

    public async Task StartAsync()
    {
        var pid = Environment.ProcessId;
        // A PID means nothing outside its own namespace, so the watchdog below matches on both: two runs in containers on one daemon see the same small PIDs and would otherwise reap each other's containers.
        var pidNamespace = Ilmarinen.Docker.LinuxInterop.GetPidNamespaceId();
        var ownerFilters = $"--filter label=ilmarinen.test.pid={pid}" + (pidNamespace != null ? $" --filter 'label=ilmarinen.test.pidns={pidNamespace}'" : "");

        await PullImageIfNeededAsync();

        // Create container with PID label for watchdog-based cleanup
        // Use empty HostPort to let Docker assign a random available port (avoids race conditions)
        var response = await _client.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = PostgresImage,
            Labels = OwnerLabels(pid, pidNamespace),
            Env =
            [
                $"POSTGRES_DB={Database}",
                $"POSTGRES_USER={Username}",
                $"POSTGRES_PASSWORD={Password}",
                "POSTGRES_INITDB_ARGS=--nosync",
                "PGDATA=/dev/shm/pgdata"
            ],
            HostConfig = new HostConfig
            {
                PortBindings = new Dictionary<string, IList<PortBinding>>
                {
                    ["5432/tcp"] = [new() { HostPort = "" }]
                },
                AutoRemove = true,
                Tmpfs = new Dictionary<string, string>
                {
                    ["/dev/shm"] = "rw,nosuid,nodev,size=256m"
                }
            }
        });

        _containerId = response.ID;
        await _client.Containers.StartContainerAsync(_containerId, new ContainerStartParameters());

        // Get the dynamically assigned port
        var inspect = await _client.Containers.InspectContainerAsync(_containerId);
        var hostPort = inspect.NetworkSettings.Ports["5432/tcp"].First().HostPort;
        Port = int.Parse(hostPort);

        // Spawn detached watchdog that kills containers if test process dies.
        // Uses setsid -f to create new session AND fork - this makes the watchdog:
        // 1. Immune to SIGHUP when parent dies
        // 2. Independent of parent's file descriptors (no broken pipe issues)
        // We can't track/kill this process (it's double-forked), but that's fine - on normal dispose the container is already stopped.
        Process.Start(new ProcessStartInfo
        {
            FileName = "setsid",
            Arguments = $"-f /bin/sh -c \"while kill -0 {pid} 2>/dev/null; do sleep 1; done; docker rm -f $(docker ps -aq {ownerFilters}) 2>/dev/null; docker network rm $(docker network ls -q {ownerFilters}) 2>/dev/null\" </dev/null >/dev/null 2>&1",
            UseShellExecute = false,
            CreateNoWindow = true
        });

        await WaitForReadyAsync();
    }

    private async Task WaitForReadyAsync()
    {
        var warnAfter = TimeSpan.FromSeconds(30);
        var timeout = TimeSpan.FromMinutes(10);
        var warned = false;
        var start = DateTime.UtcNow;

        while (DateTime.UtcNow - start < timeout)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync("localhost", Port);

                // Port is open, but PostgreSQL might not be ready yet — try a simple connection
                await using var conn = new Npgsql.NpgsqlConnection(ConnectionString);
                await conn.OpenAsync();
                return;
            }
            catch (Exception ex) when (ex is SocketException or Npgsql.NpgsqlException)
            {
                // Not listening yet, or listening but not yet accepting connections: both are what starting looks like.
                if (!warned && DateTime.UtcNow - start > warnAfter)
                {
                    warned = true;
                    TestContext.Progress.WriteLine(
                        $"WARNING: PostgreSQL container on port {Port} not ready after {warnAfter.TotalSeconds}s, still waiting...");
                }
                await Task.Delay(100);
            }
        }

        throw new TimeoutException($"PostgreSQL container did not become ready within {timeout}");
    }

    private static Dictionary<string, string> OwnerLabels(int pid, string? pidNamespace)
    {
        var labels = new Dictionary<string, string> { ["ilmarinen.test.pid"] = pid.ToString() };
        if (pidNamespace != null)
        {
            labels["ilmarinen.test.pidns"] = pidNamespace;
        }
        return labels;
    }

    private async Task PullImageIfNeededAsync()
    {
        try
        {
            await _client.Images.InspectImageAsync(PostgresImage);
        }
        catch (DockerImageNotFoundException)
        {
            await _client.Images.CreateImageAsync(
                new ImagesCreateParameters { FromImage = PostgresImage },
                null,
                new Progress<JSONMessage>());
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_containerId != null)
        {
            try
            {
                await _client.Containers.StopContainerAsync(_containerId, new ContainerStopParameters());
            }
            catch (DockerContainerNotFoundException)
            {
                // Already stopped, and so already removed (AutoRemove).
            }
            catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // Already stopped, and AutoRemove is removing it.
            }
        }
        _client.Dispose();
    }

    private static DockerClient CreateDockerClient()
    {
        var dockerHost = Environment.GetEnvironmentVariable("DOCKER_HOST");

        if (!string.IsNullOrEmpty(dockerHost))
        {
            return new DockerClientConfiguration(new Uri(dockerHost)).CreateClient();
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new DockerClientConfiguration(new Uri("npipe://./pipe/docker_engine")).CreateClient();
        }

        return new DockerClientConfiguration(new Uri("unix:///var/run/docker.sock")).CreateClient();
    }

}
