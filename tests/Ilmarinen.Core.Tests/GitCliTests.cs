using Ilmarinen.Worker.Services;
using NUnit.Framework;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using static Ilmarinen.Core.Tests.GitTestRepos;

namespace Ilmarinen.Core.Tests;

/// <summary>The git command line as the worker runs it: what it acts on, what stops it, and what it hands a remote.</summary>
[TestFixture]
[NonParallelizable]
public class GitCliTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        Environment.SetEnvironmentVariable("SSH_ASKPASS", null);
        _dir = Path.Combine(Path.GetTempPath(), $"gitcli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("SSH_ASKPASS", null);
        ForceDeleteDirectory(_dir);
    }

    /// <summary>A mirror too broken for git to recognise lives inside the workspace root, which might itself be inside some repository; git must fail on it rather than act on that one.</summary>
    [Test]
    public void Run_DirectoryThatIsNoRepository_FailsEvenInsideOne()
    {
        InitRepo(_dir);
        var broken = Path.Combine(_dir, "broken.git");
        Directory.CreateDirectory(broken);

        Assert.Throws<GitCommandException>(() => GitCli.Run(broken, "rev-parse", "--git-dir"));
    }

    [Test]
    public void RunRemote_RemoteThatStopsAnswering_Fails()
    {
        using var remote = new SilentRemote();
        var clock = Stopwatch.StartNew();

        Assert.Throws<GitCommandException>(() => GitCli.RunRemote(_dir, null, TimeSpan.FromSeconds(1), CancellationToken.None, "ls-remote", remote.Url));

        Assert.That(clock.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1)), "it waited out the stall, rather than failing for some other reason");
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public void RunRemote_Cancelled_KillsGitAndThrowsCancelled()
    {
        using var remote = new SilentRemote();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var clock = Stopwatch.StartNew();

        Assert.Catch<OperationCanceledException>(() => GitCli.RunRemote(_dir, null, TimeSpan.FromSeconds(60), cancel.Token, "ls-remote", remote.Url));

        Assert.That(clock.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(0.9)), "git was still waiting when the cancel came");
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public async Task RunRemote_WithToken_AnswersTheChallenge()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/private.git";
        var authorizations = new List<string?>();
        var serving = ServeChallengeThenNotFoundAsync(listener, authorizations);

        Assert.Throws<GitCommandException>(() => GitCli.RunRemote(_dir, new GitCredential(url, "s3cret"), TimeSpan.FromSeconds(10), CancellationToken.None, "ls-remote", url));
        listener.Stop();
        await serving;

        Assert.That(authorizations, Has.Count.GreaterThanOrEqualTo(2));
        Assert.That(authorizations[0], Is.Null, "nothing sent before the remote asks");
        Assert.That(authorizations[1], Is.EqualTo("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("git:s3cret"))));
    }

    /// <summary>The token is for its repository's host: another that challenges (a redirect's target, a proxy, the same host on another port) gets nothing.</summary>
    [Test]
    public async Task RunRemote_WithToken_ChallengeFromAnotherHost_GetsNothing()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/private.git";
        using var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        var tokenHome = $"http://127.0.0.1:{((IPEndPoint)elsewhere.LocalEndpoint).Port}/private.git";
        elsewhere.Stop();
        var authorizations = new List<string?>();
        var serving = ServeChallengeThenNotFoundAsync(listener, authorizations);

        Assert.Throws<GitCommandException>(() => GitCli.RunRemote(_dir, new GitCredential(tokenHome, "s3cret"), TimeSpan.FromSeconds(10), CancellationToken.None, "ls-remote", url));
        listener.Stop();
        await serving;

        Assert.That(authorizations, Is.Not.Empty, "the remote was asked");
        Assert.That(authorizations, Is.All.Null);
    }

    /// <summary>Over ssh or a local path a token can't be offered at all, and quietly fetching without it would fail far from the cause.</summary>
    [TestCase("git@github.com:Org/Repo.git")]
    [TestCase("ssh://git@github.com/Org/Repo")]
    [TestCase("/srv/repos/repo.git")]
    public void RemoteStartInfo_TokenForANonHttpRemote_IsRefused(string remoteUrl)
    {
        Assert.Throws<ArgumentException>(() => GitCli.RemoteStartInfo(_dir, new GitCredential(remoteUrl, "s3cret"), TimeSpan.FromSeconds(60), ["ls-remote", remoteUrl]));
    }

    [Test]
    public void RemoteStartInfo_TokenIsNotInTheArguments()
    {
        var startInfo = GitCli.RemoteStartInfo(_dir, new GitCredential("https://example.invalid/repo.git", "s3cret"), TimeSpan.FromSeconds(60), ["ls-remote", "https://example.invalid/repo.git"]);

        Assert.That(startInfo.ArgumentList.Where(a => a.Contains("s3cret")), Is.Empty);
        Assert.That(startInfo.Environment[GitCli.TokenVariable], Is.EqualTo("s3cret"));
    }

    /// <summary>git would ask SSH_ASKPASS for a password it wasn't given, and on a desktop that's a dialog nobody answers.</summary>
    [Test]
    public void StartInfo_LeavesOutSshAskpass()
    {
        Environment.SetEnvironmentVariable("SSH_ASKPASS", "/usr/bin/ksshaskpass");

        var startInfo = GitCli.RemoteStartInfo(_dir, null, TimeSpan.FromSeconds(60), ["ls-remote", "https://example.invalid/repo.git"]);

        Assert.That(startInfo.Environment.ContainsKey("SSH_ASKPASS"), Is.False);
    }

    /// <summary>Answers every request with a Basic challenge until one carries credentials, then 404s; records each request's Authorization header.</summary>
    private static async Task ServeChallengeThenNotFoundAsync(TcpListener listener, List<string?> authorizations)
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // Stopped: the test is done with it.
                return;
            }

            using (socket)
            await using (var stream = new NetworkStream(socket))
            {
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? authorization = null;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        authorization = line["Authorization:".Length..].Trim();
                    }
                }
                authorizations.Add(authorization);

                var response = authorization == null
                    ? "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            }
        }
    }
}
