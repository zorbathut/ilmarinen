using Docker.DotNet.Models;
using Docker.DotNet;
using System.Net;
using Ilmarinen.Execution;
using Ilmarinen.Models;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Docker;

/// <summary>
/// IJobContext implementation that uses Docker.
/// </summary>
public class DockerJobContext : IJobContext
{
    private readonly DockerClient _client;
    private readonly string _containerId;
    private readonly string _containerWorkDir;
    private readonly string _localWorkDir;
    private readonly string _hostWorkDir;
    private readonly string _networkName;
    private readonly Func<string, string?> _secretProvider;
    private readonly Func<string, string?, Task<ArtifactRef>>? _artifactSaver;
    private readonly Action<string, string>? _onOutput;
    private readonly string? _userSpec;
    private readonly uint? _dockerSocketGid;
    private readonly List<string> _serviceContainerIds = [];

    public string Branch { get; }
    public string Commit { get; }

    /// <summary>
    /// Creates a job context. The three workdir parameters are three path perspectives on the same workspace; localWorkDir and hostWorkDir differ when this process itself runs in a container.
    /// </summary>
    /// <param name="containerWorkDir">Workspace path inside the job container (used as the exec working directory)</param>
    /// <param name="localWorkDir">Workspace path on this process's own filesystem (used for direct file access like artifact reads)</param>
    /// <param name="hostWorkDir">Workspace path as seen by the Docker daemon's host (used for -v bind mount arguments)</param>
    public DockerJobContext(
        DockerClient client,
        string containerId,
        string containerWorkDir,
        string localWorkDir,
        string hostWorkDir,
        string networkName,
        string branch,
        string commit,
        Func<string, string?> secretProvider,
        Func<string, string?, Task<ArtifactRef>>? artifactSaver = null,
        Action<string, string>? onOutput = null,
        string? userSpec = null,
        uint? dockerSocketGid = null)
    {
        _client = client;
        _containerId = containerId;
        _containerWorkDir = containerWorkDir;
        _localWorkDir = localWorkDir;
        _hostWorkDir = hostWorkDir;
        _networkName = networkName;
        Branch = branch;
        Commit = commit;
        _secretProvider = secretProvider;
        _artifactSaver = artifactSaver;
        _onOutput = onOutput;
        _userSpec = userSpec;
        _dockerSocketGid = dockerSocketGid;
    }

    public async Task<CommandResult> TryExec(string command, params string[] args)
    {
        var cmd = new List<string> { command };
        cmd.AddRange(args);

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        var exitCode = await DockerExec.RunAsync(_client, _containerId, cmd, _containerWorkDir, _userSpec, (isStdout, chunk) =>
        {
            if (isStdout)
            {
                stdoutBuilder.Append(chunk);
                Console.Write(chunk);
                _onOutput?.Invoke("o", chunk);
            }
            else
            {
                stderrBuilder.Append(chunk);
                Console.Error.Write(chunk);
                _onOutput?.Invoke("e", chunk);
            }
            return Task.CompletedTask;
        });

        return new CommandResult
        {
            ExitCode = exitCode,
            Stdout = stdoutBuilder.ToString(),
            Stderr = stderrBuilder.ToString()
        };
    }

    public async Task<CommandResult> Exec(string command, params string[] args)
    {
        var result = await TryExec(command, args);
        if (!result.Success)
        {
            throw new CommandException(command, args, result.ExitCode, result.Stdout, result.Stderr, result);
        }
        return result;
    }

    public Task<CommandResult> TryShell(string script)
    {
        return TryExec("/bin/sh", "-c", script);
    }

    /// <summary>
    /// Builds the docker run command with user/group and workspace settings.
    /// </summary>
    internal string BuildDockerRunCommand(ImageRef image, string[] command)
    {
        var cmdStr = string.Join(" ", command.Select(EscapeShellArg));
        var userArg = _userSpec != null ? $"--user {_userSpec} " : "";
        var groupArg = _dockerSocketGid.HasValue ? $"--group-add {_dockerSocketGid.Value} " : "";
        // Set HOME and common cache dirs to /tmp when running as non-root (no passwd entry for the UID)
        var envArg = _userSpec != null ? "-e HOME=/tmp -e DOCKER_CONFIG=/tmp/.docker " : "";
        return $"docker run --rm {userArg}{groupArg}{envArg}-v {EscapeShellArg($"{_hostWorkDir}:/workspace")} -w /workspace --network {EscapeShellArg(_networkName)} {EscapeShellArg(image.Reference)} {cmdStr}";
    }

    public async Task<CommandResult> Shell(string script)
    {
        var result = await TryShell(script);
        if (!result.Success)
        {
            throw new ShellException(script, result.ExitCode, result.Stdout, result.Stderr, result);
        }
        return result;
    }

    public string Secret(string name)
    {
        return _secretProvider(name)
            ?? throw new InvalidOperationException($"Secret '{name}' not found");
    }

    public async Task<ImageRef> BuildImage(string dockerfile, string? tag = null, string? context = null, IDictionary<string, string>? buildArgs = null)
    {
        var imageTag = tag ?? GenerateBuildTag();

        // Use docker build via exec in the container (requires docker socket mount)
        // Shell throws ShellException on failure
        await Shell(BuildDockerBuildCommand(dockerfile, imageTag, context ?? ".", buildArgs));

        return ImageRef.From(imageTag);
    }

    /// <summary>The tag for an image built without one. It names the job's network, which is what ties the image to the run: the run removes it at its end, or a reaper does once the network is gone.</summary>
    internal string GenerateBuildTag()
    {
        return DockerReaper.BuildTagFor(_networkName);
    }

    /// <summary>
    /// The command `ilmarinen-agent build` runs in the step: docker's output goes to stderr so that stdout carries only the image reference, which is what callers capture, and docker's exit code is the command's.
    /// </summary>
    internal static string BuildAgentBuildCommand(string? dockerfile, string imageTag, string context, IDictionary<string, string>? buildArgs)
    {
        return $"{BuildDockerBuildCommand(dockerfile, imageTag, context, buildArgs)} >&2 && printf '%s\\n' {EscapeShellArg(imageTag)}";
    }

    /// <summary>
    /// Builds the docker build command for an image built from the workspace. With no <paramref name="dockerfile"/>, docker uses the context's own Dockerfile.
    /// </summary>
    internal static string BuildDockerBuildCommand(string? dockerfile, string imageTag, string context, IDictionary<string, string>? buildArgs)
    {
        // Escape paths for shell (handle spaces and special characters)
        var fileArg = dockerfile != null ? $"-f {EscapeShellArg(dockerfile)} " : "";
        var escapedContext = EscapeShellArg(context);

        // Build the --build-arg flags
        var buildArgsStr = "";
        if (buildArgs != null)
        {
            foreach (var (key, value) in buildArgs)
            {
                buildArgsStr += $" --build-arg {EscapeShellArg($"{key}={value}")}";
            }
        }

        return $"docker build {fileArg}-t {EscapeShellArg(imageTag)}{buildArgsStr} {escapedContext}";
    }

    /// <summary>
    /// Escapes a string for safe use as a shell argument.
    /// </summary>
    internal static string EscapeShellArg(string arg)
    {
        // Always single-quote — the string is evaluated by /bin/sh -c, and any unquoted arg is one metacharacter (;, *, ~, $?, ...) away from being split or expanded by that outer shell; an empty arg would vanish from argv entirely. Don't reintroduce a "no special characters" fast path: enumerating the safe set is exactly how this went wrong before.
        return "'" + arg.Replace("'", "'\\''") + "'";
    }

    public async Task<CommandResult> TryRun(ImageRef image, params string[] command)
    {
        return await TryShell(BuildDockerRunCommand(image, command));
    }

    public async Task<CommandResult> Run(ImageRef image, params string[] command)
    {
        var result = await TryRun(image, command);
        if (!result.Success)
        {
            throw new NestedContainerException(
                image.Reference,
                command,
                result.ExitCode,
                result.Stdout,
                result.Stderr);
        }
        return result;
    }

    public async Task<IServiceHandle> StartService(ImageRef image, string name, int[]? ports = null)
    {
        // Prefix container name with network name to avoid collisions between concurrent/stale runs
        var containerName = $"{_networkName}-{name}";
        var command = BuildDockerServiceCommand(image, containerName, ports);
        var result = await TryShell(command);

        if (!result.Success)
        {
            throw new ShellException(
                command,
                result.ExitCode,
                result.Stdout,
                result.Stderr,
                result);
        }

        var containerId = result.Stdout.Trim();
        _serviceContainerIds.Add(containerId);

        return new DockerServiceHandle(containerId, containerName, this);
    }

    /// <summary>
    /// Builds the docker command that starts a service container in the background.
    /// </summary>
    internal string BuildDockerServiceCommand(ImageRef image, string containerName, int[]? ports)
    {
        var portsArg = ports != null ? string.Join(" ", ports.Select(p => $"-p {p}")) : "";
        // Connect to network so services can communicate
        return $"docker run -d --name {EscapeShellArg(containerName)} --network {EscapeShellArg(_networkName)} {portsArg} {EscapeShellArg(image.Reference)}";
    }

    /// <summary>
    /// Builds the command one health-check attempt runs: nc for a tcp:// URL, curl otherwise.
    /// </summary>
    internal static string BuildHealthCheckCommand(string url)
    {
        if (url.StartsWith("tcp://"))
        {
            // TCP health check using nc (netcat)
            var parts = url["tcp://".Length..].Split(':');
            var host = parts[0];
            var port = parts.Length > 1 ? parts[1] : "80";
            return $"nc -z {EscapeShellArg(host)} {EscapeShellArg(port)}";
        }

        // HTTP health check using curl
        return $"curl -sf {EscapeShellArg(url)}";
    }

    public async Task WaitForHealthy(string url, TimeSpan? timeout = null)
    {
        var actualTimeout = timeout ?? TimeSpan.FromSeconds(60);
        var deadline = DateTime.UtcNow + actualTimeout;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var result = await TryShell(BuildHealthCheckCommand(url));

                if (result.Success)
                    return;
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict || ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The step container is gone, so no health check will ever run from it again — a cancelled job would otherwise sit here until the timeout.
                throw;
            }
            catch (Exception ex)
            {
                // A health check that can't run yet is normal while the service is starting; a service that never comes up ends at the timeout below.
                _onOutput?.Invoke("m", $"Health check for {url} could not run, retrying: {ex.Message}\n");
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"Service at {url} did not become healthy within {actualTimeout}");
    }

    public async Task<ArtifactRef> SaveArtifact(string path, string? name = null)
    {
        if (_artifactSaver == null)
        {
            throw new InvalidOperationException("Artifact saving is not configured for this context");
        }

        // Resolve path - relative paths are relative to /workspace. The file is read by this process, so resolve against _localWorkDir, not _hostWorkDir (which is only meaningful to the Docker daemon and may not exist on our filesystem when we run in a container).
        string localPath;
        if (path.StartsWith("/workspace/"))
        {
            localPath = Path.Combine(_localWorkDir, path["/workspace/".Length..]);
        }
        else if (path.StartsWith("/"))
        {
            // Absolute path outside /workspace - not supported via bind mount
            throw new ArgumentException($"Cannot save artifact from absolute path outside /workspace: {path}");
        }
        else
        {
            // Relative path
            localPath = Path.Combine(_localWorkDir, path);
        }

        if (!File.Exists(localPath))
        {
            throw new FileNotFoundException($"Artifact file not found: {path}", localPath);
        }

        return await _artifactSaver(localPath, name);
    }

    internal async Task StopServiceAsync(string containerId)
    {
        // Removed from the host rather than by exec'ing docker inside the step container, which is already dead by the time a cancelled step cleans up — its services would outlive the job. Force, because a service's PID 1 need not answer SIGTERM, and with its volumes, or an image that declares one (redis, postgres) leaves an anonymous volume behind every run.
        try
        {
            await _client.Containers.RemoveContainerAsync(containerId,
                new ContainerRemoveParameters { Force = true, RemoveVolumes = true });
        }
        catch (DockerContainerNotFoundException)
        {
            // Already gone, which is where this was heading anyway.
        }

        _serviceContainerIds.Remove(containerId);
    }

    public async Task CleanupAsync()
    {
        foreach (var id in _serviceContainerIds.ToList())
        {
            try
            {
                await StopServiceAsync(id);
            }
            catch (Exception ex)
            {
                // Best effort: a leaked service container is better than a step that fails in its own teardown.
                _onOutput?.Invoke("m", $"Warning: failed to remove service container {id[..12]}: {ex.Message}\n");
            }
        }
    }
}

internal class DockerServiceHandle : IServiceHandle
{
    private readonly string _containerId;
    private readonly DockerJobContext _context;

    public string Name { get; }

    public DockerServiceHandle(string containerId, string name, DockerJobContext context)
    {
        _containerId = containerId;
        Name = name;
        _context = context;
    }

    public async Task StopAsync()
    {
        await _context.StopServiceAsync(_containerId);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
