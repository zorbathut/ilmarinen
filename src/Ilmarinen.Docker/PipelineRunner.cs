using Docker.DotNet.Models;
using Docker.DotNet;
using Ilmarinen.Models;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Docker;

/// <summary>
/// Runs pipeline steps using Docker.
/// </summary>
public class PipelineRunner : IDisposable
{
    private readonly DockerClient _client;
    private readonly string _workDir;
    private readonly string _hostWorkDir;
    private readonly string? _workerContainerId;
    private readonly Func<string, string?> _secretProvider;
    private readonly Func<string, string?, Task<ArtifactRef>>? _artifactSaver;
    private readonly Action<string, string>? _onOutput;
    private readonly Func<PipelineEvent, Task>? _onEvent;
    private volatile PipelineProgress? _progress;
    private readonly string? _userSpec;
    private readonly uint? _dockerSocketGid;

    /// <summary>
    /// Creates a new PipelineRunner.
    /// </summary>
    /// <param name="workDir">Working directory for local file operations (defaults to current directory)</param>
    /// <param name="hostWorkDir">Host-side path for Docker bind mounts. When running in Docker, this should be the
    /// actual host path that maps to workDir. Defaults to workDir (correct for non-containerized execution).</param>
    /// <param name="workerContainerId">Container ID of the worker when running in Docker-in-Docker.
    /// Used to connect the worker to job networks for AgentApiServer communication.</param>
    /// <param name="secretProvider">Function to resolve secrets (defaults to environment variables)</param>
    /// <param name="artifactSaver">Optional custom artifact saver. If not provided, uses local filesystem storage.</param>
    /// <param name="onOutput">Optional callback for log output. First parameter is type ("o" for stdout, "e" for stderr), second is data.</param>
    /// <param name="onEvent">Optional observer of step and pull events, awaited in place: StepContainerEnding holds up the container's removal until it returns.</param>
    public PipelineRunner(
        string? workDir = null,
        string? hostWorkDir = null,
        string? workerContainerId = null,
        Func<string, string?>? secretProvider = null,
        Func<string, string?, Task<ArtifactRef>>? artifactSaver = null,
        Action<string, string>? onOutput = null,
        Func<PipelineEvent, Task>? onEvent = null)
    {
        _client = DockerClientFactory.Create();
        _workDir = workDir ?? Directory.GetCurrentDirectory();
        _hostWorkDir = hostWorkDir ?? _workDir;
        _workerContainerId = workerContainerId;
        _secretProvider = secretProvider ?? (name => Environment.GetEnvironmentVariable(name));
        _artifactSaver = artifactSaver;
        _onOutput = onOutput;
        _onEvent = onEvent;
        _userSpec = LinuxInterop.GetUserSpec();
        _dockerSocketGid = LinuxInterop.GetDockerSocketGid();
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    /// <summary>The Docker network this run's containers share, once it has one. For tests that need to look at what the run left behind.</summary>
    internal string? NetworkName { get; private set; }

    /// <summary>Where the run is now; null until its network exists. Safe to read from another thread.</summary>
    public PipelineProgress? Progress
    {
        get { return _progress; }
    }

    private async Task RaiseAsync(PipelineEvent e)
    {
        if (_onEvent != null)
        {
            await _onEvent(e);
        }
    }

    /// <summary>
    /// Write informational message to both console and log output callback.
    /// </summary>
    private void WriteInfo(string message)
    {
        Console.WriteLine(message);
        _onOutput?.Invoke("m", message + "\n");
    }

    public async Task<bool> RunAsync(IReadOnlyList<Step<object?>> steps, CancellationToken cancellationToken = default)
    {
        var branch = await GetGitBranch();
        var commit = await GetGitCommit();
        var networkName = $"ilmarinen-{Guid.NewGuid():N}";
        NetworkName = networkName;
        var runId = Guid.CreateVersion7();

        // Set up artifact saver (use custom if provided, otherwise save to local filesystem)
        var artifactSaver = _artifactSaver ?? CreateLocalArtifactSaver(runId);

        WriteInfo($"Running {steps.Count} step(s)...");
        WriteInfo($"Branch: {branch}, Commit: {commit[..Math.Min(8, commit.Length)]}");
        WriteInfo("");

        // Start the agent API server (starts automatically in constructor)
        await using var apiServer = new AgentApiServer();
        WriteInfo($"Agent API: http://localhost:{apiServer.Port}");
        WriteInfo("");

        // Create a network for this pipeline run
        await CreateNetworkAsync(networkName);
        _progress = new PipelineProgress(networkName, null, null, null);

        // Images earlier steps returned, so a step that runs one is known to depend on the step that made it.
        var producedImages = new HashSet<string>();

        try
        {
            for (var index = 0; index < steps.Count; index++)
            {
                var step = steps[index];
                cancellationToken.ThrowIfCancellationRequested();

                // Resolve image lazily (may depend on previous step outputs)
                var image = step.ImageResolver();

                WriteInfo($"=== Step: {step.Name} ===");
                WriteInfo($"Image: {image}");

                _progress = new PipelineProgress(networkName, index, step.Name, null);
                await RaiseAsync(new PipelineEvent
                {
                    Kind = PipelineEventKind.StepStarted,
                    Timestamp = DateTimeOffset.UtcNow,
                    StepIndex = index,
                    StepName = step.Name,
                    Image = image.Reference,
                    ImageFromEarlierStep = producedImages.Contains(image.Reference)
                });

                string status;
                try
                {
                    if (await RunStepAsync(step, index, image, branch, commit, networkName, apiServer, artifactSaver, cancellationToken) is ImageRef produced)
                    {
                        producedImages.Add(produced.Reference);
                    }
                    status = "Success";
                    WriteInfo($"=== {step.Name}: SUCCESS ===");
                    WriteInfo("");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    WriteInfo($"=== {step.Name}: CANCELLED ===");
                    await RaiseStepEndedAsync(index, step.Name, "Cancelled");
                    throw;
                }
                catch (Exception ex)
                {
                    WriteInfo($"=== {step.Name}: FAILED ===");
                    WriteInfo($"Error: {ex.Message}");
                    await RaiseStepEndedAsync(index, step.Name, "Failed");
                    return false;
                }
                await RaiseStepEndedAsync(index, step.Name, status);
            }

            WriteInfo("All steps completed successfully!");
            return true;
        }
        finally
        {
            _progress = new PipelineProgress(networkName, null, null, null);

            // Clean up the network
            await RemoveNetworkAsync(networkName);
        }
    }

    private async Task RaiseStepEndedAsync(int index, string name, string status)
    {
        await RaiseAsync(new PipelineEvent
        {
            Kind = PipelineEventKind.StepEnded,
            Timestamp = DateTimeOffset.UtcNow,
            StepIndex = index,
            StepName = name,
            Status = status
        });
    }

    internal const string ShellScript = """
        #!/bin/sh
        set -e
        API="${ILMARINEN_API}"
        TOKEN="${ILMARINEN_TOKEN}"

        # Detect HTTP client. http <url> [json] sends a GET, or a POST of the JSON, and leaves the response body in $BODY and the client's own complaints in $ERR. It returns 0 for a 2xx response, 2 for an error response whose body is the server's reason, and 1 for anything else.
        if command -v curl >/dev/null 2>&1; then
            http() {
                if [ $# -gt 1 ]; then
                    _code=$(curl -sS -o "$BODY" -w '%{http_code}' -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d "$2" "$1" 2>"$ERR") || return 1
                else
                    _code=$(curl -sS -o "$BODY" -w '%{http_code}' -H "Authorization: Bearer $TOKEN" "$1" 2>"$ERR") || return 1
                fi
                case "$_code" in
                    2??) return 0 ;;
                    *) return 2 ;;
                esac
            }
        elif command -v wget >/dev/null 2>&1; then
            # wget keeps no body for an error response, so whatever $BODY holds after a failure is a truncated success and must not be shown. The server puts its reason in the status line instead. wget runs at its normal verbosity, into $ERR, which is shown only on failure: that is where both wgets report the status line and their own complaints (GNU's -q or -nv would hide them). One try only: GNU wget otherwise repeats a request whose connection dropped, POSTs included.
            http() {
                if [ $# -gt 1 ]; then
                    wget --tries=1 -O "$BODY" --header="Authorization: Bearer $TOKEN" --header="Content-Type: application/json" --post-data="$2" "$1" 2>"$ERR" || return 1
                else
                    wget --tries=1 -O "$BODY" --header="Authorization: Bearer $TOKEN" "$1" 2>"$ERR" || return 1
                fi
            }
        else
            echo "Error: Neither wget nor curl found" >&2
            exit 1
        fi

        # Escape a value for embedding in a JSON string literal: backslash, quote, newline, CR, tab. Other control characters are not escaped and will be rejected by the server's JSON parser — a loud 4xx over silent corruption. awk reads line-by-line, so a trailing newline on the value is dropped — fine for command arguments. The &-based gsub replacement is deliberate: it means the same thing in POSIX awks (busybox, mawk) and gawk, whereas backslash-only replacements differ between them.
        json_escape() {
            printf '%s' "$1" | awk 'BEGIN{ORS=""} NR>1{printf "\\n"} {gsub(/[\\"]/,"\\\\&"); gsub(/\r/,"\\r"); gsub(/\t/,"\\t"); print}'
        }

        # api <url> [json]: an http request that ends the command unless it succeeded, reporting why. The response lands in a file rather than a variable — command substitution strips trailing newlines, and the body is the value — made on first use so that commands which never call the API don't need a writable TMPDIR.
        BODY=""
        ERR=""
        api() {
            if [ -z "$BODY" ]; then
                BODY=$(mktemp) && ERR=$(mktemp) || { echo "Error: ilmarinen-agent needs a writable TMPDIR" >&2; exit 1; }
                trap 'rm -f "$BODY" "$ERR"' EXIT
            fi
            _rc=0; http "$@" || _rc=$?
            case "$_rc" in
                0) return 0 ;;
                2) { printf 'Error: '; cat "$BODY"; echo; } >&2 ;;
                *) { echo "Error: API request failed: $1"; cat "$ERR"; } >&2 ;;
            esac
            exit 1
        }

        # api_exec <url> <json>: run, in place of this script, the command line the API composed. The server knows what the command needs (the workspace's host path, the job's network, the user and docker group); running it here makes its output and exit code this command's own.
        api_exec() {
            api "$@"
            _command=$(cat "$BODY")
            # exec replaces the shell, so the exit trap won't get the chance.
            rm -f "$BODY" "$ERR"
            exec sh -c "$_command"
        }

        case "$1" in
            --help|-h|help)
                echo "ilmarinen-agent - In-container agent CLI"
                echo ""
                echo "Usage: ilmarinen-agent <command> [options]"
                echo ""
                echo "Commands:"
                echo "  build [-f <dockerfile>] [-t <tag>] [--build-arg KEY=VALUE]... [<context>]"
                echo "                                 Build a container image"
                echo "  run <image> [-- <command>...]  Run a container"
                echo "  info <branch|commit>           Get build info"
                echo "  secret get <name>              Get a secret value"
                echo "  --version                      Show version"
                exit 0
                ;;
            --version|-v)
                echo "ilmarinen-agent 0.1.0"
                exit 0
                ;;
            info)
                shift
                [ -z "$1" ] && { echo "Usage: ilmarinen-agent info <branch|commit>" >&2; exit 1; }
                api "${API}/api/info/$1"
                cat "$BODY"; echo
                ;;
            secret)
                shift
                [ "$1" != "get" ] || [ -z "$2" ] && { echo "Usage: ilmarinen-agent secret get <name>" >&2; exit 1; }
                api "${API}/api/secret/$2"
                cat "$BODY"
                ;;
            run)
                shift
                [ -z "$1" ] && { echo "Usage: ilmarinen-agent run <image> [-- <command>...]" >&2; exit 1; }
                image="$1"; shift
                [ "$1" = "--" ] && shift
                # Build command JSON array
                cmd="["; first=1
                for arg in "$@"; do
                    [ $first -eq 1 ] && first=0 || cmd="$cmd,"
                    cmd="$cmd\"$(json_escape "$arg")\""
                done
                cmd="$cmd]"
                api_exec "${API}/api/run-command" "{\"image\":\"$(json_escape "$image")\",\"command\":$cmd}"
                ;;
            build)
                shift
                dockerfile=""
                tag=""
                context=""
                build_args=""

                while [ $# -gt 0 ]; do
                    case "$1" in
                        -f|--file)
                            [ -z "$2" ] && { echo "Error: -f requires a dockerfile path" >&2; exit 1; }
                            dockerfile="$2"
                            shift 2
                            ;;
                        -t|--tag)
                            [ -z "$2" ] && { echo "Error: -t requires a tag" >&2; exit 1; }
                            tag="$2"
                            shift 2
                            ;;
                        --build-arg)
                            [ -z "$2" ] && { echo "Error: --build-arg requires KEY=VALUE" >&2; exit 1; }
                            # Parse KEY=VALUE
                            arg_key="${2%%=*}"
                            arg_value="${2#*=}"
                            escaped_key=$(json_escape "$arg_key")
                            escaped_value=$(json_escape "$arg_value")
                            [ -n "$build_args" ] && build_args="$build_args,"
                            build_args="$build_args\"$escaped_key\":\"$escaped_value\""
                            shift 2
                            ;;
                        -*)
                            echo "Error: Unknown option: $1" >&2
                            echo "Usage: ilmarinen-agent build [-f <dockerfile>] [-t <tag>] [--build-arg KEY=VALUE]... [<context>]" >&2
                            exit 1
                            ;;
                        *)
                            [ -n "$context" ] && { echo "Error: Multiple context directories specified" >&2; exit 1; }
                            context="$1"
                            shift
                            ;;
                    esac
                done

                [ -z "$context" ] && context="."

                json_context=$(json_escape "$context")

                # No -f leaves docker to find the context's own Dockerfile, as docker build itself would.
                payload="{\"context\":\"$json_context\""
                [ -n "$dockerfile" ] && payload="$payload,\"dockerfile\":\"$(json_escape "$dockerfile")\""
                [ -n "$tag" ] && payload="$payload,\"tag\":\"$(json_escape "$tag")\""
                [ -n "$build_args" ] && payload="$payload,\"buildArgs\":{$build_args}"
                payload="$payload}"

                api_exec "${API}/api/build-command" "$payload"
                ;;
            *)
                echo "Unknown command: $1" >&2
                echo "Run 'ilmarinen-agent --help' for usage." >&2
                exit 1
                ;;
        esac
        """;

    /// <summary>
    /// Creates a tar archive containing a single executable script.
    /// </summary>
    /// <remarks>
    /// Why a tar copy instead of bind mounting the script?
    ///
    /// In Docker-in-Docker scenarios (e.g., workers running inside containers), bind mounts
    /// reference paths on the Docker *host*, not the intermediate container. If we write
    /// the script to /tmp/foo.sh inside a worker container and try to bind-mount it into
    /// a job container, Docker looks for /tmp/foo.sh on the actual host where it doesn't
    /// exist, causing "Permission denied" errors.
    ///
    /// By using ExtractArchiveToContainerAsync, we copy the script directly into the
    /// container's filesystem, bypassing path mapping issues entirely.
    /// </remarks>
    private static MemoryStream CreateTarWithScript(string scriptContent, string fileName)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var entry = new UstarTarEntry(TarEntryType.RegularFile, fileName)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                       UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                       UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(scriptContent))
            };
            writer.WriteEntry(entry);
        }

        stream.Position = 0;
        return stream;
    }

    private Func<string, string?, Task<ArtifactRef>> CreateLocalArtifactSaver(Guid runId)
    {
        var artifactDir = Path.Combine(_workDir, ".ilmarinen", "artifacts", runId.ToString());

        return async (localPath, name) =>
        {
            var artifactId = Guid.CreateVersion7();
            var fileName = name ?? Path.GetFileName(localPath);
            var safeFileName = SanitizeFileName(fileName);
            var destFileName = $"{artifactId}-{safeFileName}";
            var destPath = Path.Combine(artifactDir, destFileName);

            Directory.CreateDirectory(artifactDir);

            await using var source = File.OpenRead(localPath);
            await using var dest = File.Create(destPath);
            await source.CopyToAsync(dest);

            var fileInfo = new FileInfo(destPath);

            WriteInfo($"Artifact saved: {fileName} ({fileInfo.Length:N0} bytes)");
            WriteInfo($"  -> {destPath}");

            return new ArtifactRef
            {
                Name = fileName,
                Size = fileInfo.Length
            };
        };
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }

    private async Task CreateNetworkAsync(string name)
    {
        // The PID namespace goes with the PID so a cleanup can tell whether the PID is one it can check: a worker in a container labels its networks with an in-container PID.
        var labels = new Dictionary<string, string>
        {
            ["ilmarinen.test.pid"] = Environment.ProcessId.ToString()
        };
        var pidNamespaceId = LinuxInterop.GetPidNamespaceId();
        if (pidNamespaceId != null)
        {
            labels["ilmarinen.test.pidns"] = pidNamespaceId;
        }

        await _client.Networks.CreateNetworkAsync(new NetworksCreateParameters
        {
            Name = name,
            Driver = "bridge",
            Labels = labels
        });

        // In Docker-in-Docker: connect worker container to the network so job containers can reach the AgentApiServer via Docker DNS
        if (_workerContainerId != null)
        {
            await WorkerNetwork.AttachAsync(_client, name, _workerContainerId, default);
        }
    }

    private async Task RemoveNetworkAsync(string name)
    {
        // In Docker-in-Docker: disconnect worker container first
        if (_workerContainerId != null)
        {
            try
            {
                await _client.Networks.DisconnectNetworkAsync(name, new NetworkDisconnectParameters
                {
                    Container = _workerContainerId
                });
            }
            catch (Exception ex)
            {
                WriteInfo($"Warning: failed to disconnect worker from network {name}: {ex.Message}");
            }
        }

        await RemoveContainersLeftOnNetworkAsync(name);

        try
        {
            await _client.Networks.DeleteNetworkAsync(name);
        }
        catch (Exception ex)
        {
            WriteInfo($"Warning: failed to remove network {name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Clears out whatever the job left on its network. A step that was cancelled never got to stop the services and nested containers it started — the shell that would have done it died with the step container — and they would otherwise outlive the job. Found with the network filter rather than the network's endpoints, which list only running containers: a docker run the cancel cut short between creating its container and starting it leaves one that never started, and one that exited stays too.
    /// </summary>
    private async Task RemoveContainersLeftOnNetworkAsync(string name)
    {
        try
        {
            var containers = await _client.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = true,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["network"] = new Dictionary<string, bool> { [name] = true }
                }
            });

            foreach (var container in containers)
            {
                // The worker's own container attaches itself in Docker-in-Docker; it outlives the job by definition, and the disconnect above should already have taken it off.
                if (_workerContainerId != null && container.ID.StartsWith(_workerContainerId, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    await _client.Containers.RemoveContainerAsync(container.ID,
                        new ContainerRemoveParameters { Force = true, RemoveVolumes = true });
                }
                catch (Exception ex)
                {
                    WriteInfo($"Warning: failed to remove container {container.ID[..12]} left on network {name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            WriteInfo($"Warning: could not check network {name} for leftover containers: {ex.Message}");
        }
    }

    /// <summary>Runs one step in its own container and returns what its action returned.</summary>
    private async Task<object?> RunStepAsync(Step<object?> step, int index, ImageRef image, string branch, string commit,
        string networkName, AgentApiServer apiServer, Func<string, string?, Task<ArtifactRef>> artifactSaver,
        CancellationToken cancellationToken = default)
    {
        // Pull the image if needed
        await PullImageIfNeeded(image.Reference);

        WriteInfo("Agent CLI: shell script");

        // Create and start the container
        var containerId = await CreateContainerAsync(image.Reference, networkName, apiServer);
        _progress = new PipelineProgress(networkName, index, step.Name, containerId);

        try
        {
            // Copy agent script into container (avoids bind mount path issues in Docker-in-Docker)
            using (var tarStream = CreateTarWithScript(ShellScript, "ilmarinen-agent"))
            {
                await _client.Containers.ExtractArchiveToContainerAsync(
                    containerId,
                    new CopyToContainerParameters { Path = "/usr/local/bin", AllowOverwriteDirWithFile = false },
                    tarStream);
            }

            await _client.Containers.StartContainerAsync(containerId, new ContainerStartParameters());

            var context = new DockerJobContext(
                _client,
                containerId,
                containerWorkDir: "/workspace",
                localWorkDir: _workDir,
                hostWorkDir: _hostWorkDir,
                networkName,
                branch,
                commit,
                _secretProvider,
                artifactSaver,
                _onOutput,
                _userSpec,
                _dockerSocketGid);

            // Set the context on the API server so CLI requests are routed correctly
            apiServer.SetContext(context);

            try
            {
                // When cancelled, kill the container, which kills every process in it and so ends the step's action.
                using var reg = cancellationToken.Register(() =>
                {
                    _ = KillContainerOnCancelAsync(containerId);
                });

                return await step.Action(context);
            }
            finally
            {
                await context.CleanupAsync();
            }
        }
        finally
        {
            await RaiseAsync(new PipelineEvent
            {
                Kind = PipelineEventKind.StepContainerEnding,
                Timestamp = DateTimeOffset.UtcNow,
                StepIndex = index,
                StepName = step.Name,
                ContainerId = containerId
            });

            // Force-remove the container, which kills it outright. Don't stop it gracefully first: SIGTERM reaches only the container's PID 1, never the processes the step exec'd, so a graceful stop gives nothing a chance to clean up and just waits out its timeout. Best-effort: a failure here means a leaked container, so leave a breadcrumb.
            try
            {
                await _client.Containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true, RemoveVolumes = true });
            }
            catch (Exception ex)
            {
                WriteInfo($"Warning: failed to remove container {containerId[..12]}: {ex.Message}");
            }
        }
    }

    /// <summary>Fire-and-forget from the cancellation callback, which can't await, so a failed kill has to report itself: otherwise the cancel silently doesn't happen.</summary>
    private async Task KillContainerOnCancelAsync(string containerId)
    {
        try
        {
            await _client.Containers.KillContainerAsync(containerId, new ContainerKillParameters());
        }
        catch (Exception ex)
        {
            WriteInfo($"Warning: failed to kill container {containerId[..12]} on cancel: {ex.Message}");
        }
    }

    private async Task PullImageIfNeeded(string image)
    {
        try
        {
            await _client.Images.InspectImageAsync(image);
        }
        catch (DockerImageNotFoundException)
        {
            WriteInfo($"Pulling image: {image}");
            await RaiseAsync(new PipelineEvent { Kind = PipelineEventKind.PullStarted, Timestamp = DateTimeOffset.UtcNow, Image = image });
            try
            {
                await _client.Images.CreateImageAsync(
                    new ImagesCreateParameters { FromImage = image },
                    null,
                    new Progress<JSONMessage>(m =>
                    {
                        if (!string.IsNullOrEmpty(m.Status))
                            WriteInfo($"  {m.Status}");
                    }));
            }
            finally
            {
                await RaiseAsync(new PipelineEvent { Kind = PipelineEventKind.PullEnded, Timestamp = DateTimeOffset.UtcNow, Image = image });
            }
        }
    }

    private async Task<string> CreateContainerAsync(string image, string networkName,
        AgentApiServer apiServer)
    {
        var binds = new List<string>
        {
            $"{_hostWorkDir}:/workspace",  // Use host path for Docker bind mounts
            "/var/run/docker.sock:/var/run/docker.sock" // For nested containers
        };

        // In Docker-in-Docker: use the worker container ID as the API host (Docker DNS resolves it); otherwise use host.docker.internal to reach the host machine
        var apiHost = _workerContainerId ?? "host.docker.internal";

        var env = new List<string>
        {
            $"ILMARINEN_API=http://{apiHost}:{apiServer.Port}",
            $"ILMARINEN_TOKEN={apiServer.Token}",
            "HOME=/tmp",                  // Writable home dir when running as non-root (no passwd entry)
            "DOCKER_CONFIG=/tmp/.docker"  // Docker CLI config dir when running as non-root
        };

        var response = await _client.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = image,
            Tty = true,
            AttachStdout = true,
            AttachStderr = true,
            WorkingDir = "/workspace",
            Cmd = ["/bin/sh", "-c", "tail -f /dev/null"], // Keep container running
            Env = env,
            User = _userSpec,
            HostConfig = new HostConfig
            {
                Binds = binds,
                NetworkMode = networkName,
                AutoRemove = false,
                ExtraHosts = ["host.docker.internal:host-gateway"],  // Enable host.docker.internal on Linux
                GroupAdd = _dockerSocketGid.HasValue ? [_dockerSocketGid.Value.ToString()] : null
            }
        });

        return response.ID;
    }

    private async Task<string> GetGitBranch()
    {
        try
        {
            var gitDir = FindGitDir(_workDir);
            if (gitDir == null) return "unknown";

            var headPath = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headPath)) return "unknown";

            var head = await File.ReadAllTextAsync(headPath);
            if (head.StartsWith("ref: refs/heads/"))
            {
                return head["ref: refs/heads/".Length..].Trim();
            }
            return head.Trim()[..8]; // Detached HEAD, return short SHA
        }
        catch
        {
            return "unknown";
        }
    }

    private async Task<string> GetGitCommit()
    {
        try
        {
            var gitDir = FindGitDir(_workDir);
            if (gitDir == null) return "unknown";

            var headPath = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headPath)) return "unknown";

            var head = (await File.ReadAllTextAsync(headPath)).Trim();

            if (head.StartsWith("ref: "))
            {
                var refPath = Path.Combine(gitDir, head["ref: ".Length..]);
                if (File.Exists(refPath))
                {
                    return (await File.ReadAllTextAsync(refPath)).Trim();
                }
            }

            return head;
        }
        catch
        {
            return "unknown";
        }
    }

    private static string? FindGitDir(string startDir)
    {
        var dir = startDir;
        while (dir != null)
        {
            var gitDir = Path.Combine(dir, ".git");
            if (Directory.Exists(gitDir)) return gitDir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }
}
