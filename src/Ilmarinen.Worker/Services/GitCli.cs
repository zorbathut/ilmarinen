using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Worker.Services;

/// <summary>
/// Runs the git command-line tool on repositories the worker manages, insulated from the host's git setup and from what steps left in the repository.
/// </summary>
public static class GitCli
{
    /// <summary>
    /// Long enough for any local operation on a large repository; a git still running past it is stuck, and the job fails rather than holding the worker.
    /// </summary>
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The environment variable the credential helper reads a git token from; see <see cref="RemoteStartInfo"/>.</summary>
    internal const string TokenVariable = "ILMARINEN_GIT_TOKEN";

    /// <summary>How much of what git printed to stderr an error carries: the end, where git says what went wrong, after any progress output.</summary>
    private const int StderrTailLines = 20;

    /// <summary>How often a wait on git looks up to see whether a kill failed.</summary>
    private static readonly TimeSpan KillPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a killed git's output may take to finish draining.</summary>
    private static readonly TimeSpan DrainAfterKill = TimeSpan.FromSeconds(10);

    /// <summary>Runs a git command that touches only the local disk.</summary>
    /// <exception cref="GitCommandException">Thrown if git fails or times out.</exception>
    public static void Run(string workDir, params string[] args)
    {
        Execute(StartInfo(workDir, args), args, LocalTimeout, CancellationToken.None);
    }

    /// <summary>
    /// Runs a git command that talks to a remote, and returns what it printed to stdout. It has no time limit, since a first fetch of a big repository on a slow link takes as long as it takes; instead a transfer that goes silent for <paramref name="stallTime"/> fails, and cancelling <paramref name="cancellationToken"/> kills git.
    /// </summary>
    /// <exception cref="GitCommandException">Thrown if git fails or stalls.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> was cancelled.</exception>
    public static string RunRemote(string workDir, GitCredential? credential, TimeSpan stallTime, CancellationToken cancellationToken, params string[] args)
    {
        return Execute(RemoteStartInfo(workDir, credential, stallTime, args), args, Timeout.InfiniteTimeSpan, cancellationToken);
    }

    internal static ProcessStartInfo StartInfo(string workDir, string[] args)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        // The worker's own environment and the host's git config would otherwise steer every call: GIT_DIR and friends can point it at another repository, and system or user config can forbid file transports, demand fsck, rewrite URLs or install hooks
        foreach (var key in startInfo.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
        {
            startInfo.Environment.Remove(key);
        }

        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        // A desktop session sets this (KDE's ksshaskpass), and git asks it for a password it wasn't given: a dialog nobody answers, which git would wait on forever
        startInfo.Environment.Remove("SSH_ASKPASS");

        // workDir is the repository itself: one too broken for git to recognise must fail, not be mistaken for whatever repository encloses it
        var parent = Path.GetDirectoryName(Path.GetFullPath(workDir));
        if (parent != null)
        {
            startInfo.Environment["GIT_CEILING_DIRECTORIES"] = parent;
        }

        // Steps run as root and may chown the repository, which git otherwise refuses to touch; and whatever hooks or fsmonitor a step configured there must not run inside the worker
        foreach (var setting in new[] { "safe.directory=*", "core.hooksPath=/dev/null", "core.fsmonitor=false", "protocol.file.allow=always" })
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(setting);
        }

        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(workDir);
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    /// <summary>
    /// <see cref="StartInfo"/>, plus what talking to a remote needs. A token never goes in the arguments, which every user on the host can read: a credential helper reads it from the environment, which only the worker's own user can, and answers a challenge with it, as git's own helpers would, but only from the token's own repository host: a redirect's target or a proxy that asks gets nothing.
    /// </summary>
    internal static ProcessStartInfo RemoteStartInfo(string workDir, GitCredential? credential, TimeSpan stallTime, string[] args)
    {
        // curl's low-speed check counts the wait for a response too, so it ends a connection that went silent at any point; whole seconds, and never 0, which turns it off
        var stallSeconds = Math.Max(1, (int)Math.Ceiling(stallTime.TotalSeconds));
        var startInfo = StartInfo(workDir, ["-c", "http.lowSpeedLimit=1", "-c", $"http.lowSpeedTime={stallSeconds}", .. args]);

        // ssh has no low-speed check, but its keepalives notice a dead peer; in batch mode it fails rather than asking anyone anything; and without multiplexing no lingering master holds git's output open after git is gone
        startInfo.Environment["GIT_SSH_COMMAND"] = $"ssh -o BatchMode=yes -o ServerAliveInterval={Math.Max(1, stallSeconds / 4)} -o ServerAliveCountMax=4 -o ControlMaster=no -o ControlPath=none";

        if (credential != null)
        {
            // The empty value clears any helper list before ours, which git consults only for the token's own host; answering only "get" keeps git's store and erase calls from echoing the token back; printf, since dash's echo would read a backslash in the token as an escape
            startInfo.Environment["GIT_CONFIG_COUNT"] = "2";
            startInfo.Environment["GIT_CONFIG_KEY_0"] = "credential.helper";
            startInfo.Environment["GIT_CONFIG_VALUE_0"] = "";
            startInfo.Environment["GIT_CONFIG_KEY_1"] = $"credential.{CredentialHost(credential.RepoUrl)}.helper";
            startInfo.Environment["GIT_CONFIG_VALUE_1"] = $"!f() {{ test \"$1\" = get && printf 'username=git\\npassword=%s\\n' \"${TokenVariable}\"; }}; f";
            startInfo.Environment[TokenVariable] = credential.Token;
        }

        return startInfo;
    }

    /// <summary>The scheme and host (with any port) a credential helper is scoped to: what git matches a challenge against, path aside.</summary>
    /// <exception cref="ArgumentException">Thrown if <paramref name="repoUrl"/> isn't an http or https URL, which is the only kind a token can be offered over.</exception>
    private static string CredentialHost(string repoUrl)
    {
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"A git token can only be used with an http or https repository URL, not '{repoUrl}'.", nameof(repoUrl));
        }

        return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
    }

        private static string Execute(ProcessStartInfo startInfo, string[] args, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var command = $"git {string.Join(' ', args)}";

        Process process;
        try
        {
            process = Process.Start(startInfo)!;
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("The worker needs the git command-line tool on its PATH.", ex);
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            // The kill runs on whichever thread cancels, so it must not throw there; a kill that fails ends the wait here instead, where it can be reported
            Exception? killFailure = null;
            var deadline = timeout == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : DateTime.UtcNow + timeout;
            using (cancellationToken.Register(() => killFailure = Kill(process)))
            {
                while (!process.WaitForExit(KillPoll))
                {
                    if (Volatile.Read(ref killFailure) != null)
                    {
                        throw new GitCommandException($"{command} was cancelled, but couldn't be killed", killFailure);
                    }

                    if (DateTime.UtcNow >= deadline)
                    {
                        if (Kill(process) is { } failure)
                        {
                            throw new GitCommandException($"{command} was still running after {timeout.TotalMinutes} minutes, and couldn't be killed", failure);
                        }
                        process.WaitForExit();
                        throw new GitCommandException($"{command} was still running after {timeout.TotalMinutes} minutes and was killed: {Tail(stderr.Result)}");
                    }
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // Bounded: something git started could still hold the pipes open, and the job has already been told to stop
                Task.WaitAll([stdout, stderr], DrainAfterKill);
                cancellationToken.ThrowIfCancellationRequested();
            }

            // Both streams drain to the end, so the exit is the whole story
            stdout.Wait();
            stderr.Wait();
            if (process.ExitCode != 0)
            {
                throw new GitCommandException($"{command} failed with exit code {process.ExitCode}: {Tail(stderr.Result)}");
            }

            return stdout.Result;
        }
    }

    /// <summary>Kills git and what it started; returns why it couldn't, for the caller to report.</summary>
    private static Exception? Kill(Process process)
    {
        try
        {
            // The tree: a fetch's network side is a git-remote-https or ssh child
            process.Kill(entireProcessTree: true);
            return null;
        }
        catch (InvalidOperationException)
        {
            // Expected race: it exited on its own as the cancel or the timeout came.
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static string Tail(string stderr)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('\n', lines.TakeLast(StderrTailLines));
    }
}
