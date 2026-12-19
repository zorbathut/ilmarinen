using NUnit.Framework;
using System.IO;
using System.Linq;
using System;

namespace Ilmarinen.Core.Tests;

/// <summary>
/// The worker talks to git remotes only through the git command line (GitCli.RunRemote), which a stall cuts off and a cancel kills, so no libgit2 network call may appear in it. See CLAUDE.md "Distributed Execution".
/// </summary>
[TestFixture]
public class WorkerNetworkConventionTests
{
    private static readonly string[] LibGit2NetworkCalls = ["Commands.Fetch", "Commands.Pull", "Network.Fetch", "Network.Push", "Network.ListReferences", "ListRemoteReferences"];

    [Test]
    public void NoLibGit2NetworkCallsInTheWorker()
    {
        var workerSources = Path.Combine(RepositoryRoot(), "src", "Ilmarinen.Worker");
        var sources = Directory.GetFiles(workerSources, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.That(sources, Is.Not.Empty, "the worker's sources must be found for this check to mean anything");

        var offenders = sources
            .SelectMany(f => LibGit2NetworkCalls.Where(call => File.ReadAllText(f).Contains(call)).Select(call => $"{Path.GetRelativePath(workerSources, f)}: {call}"))
            .ToList();

        Assert.That(offenders, Is.Empty);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Ilmarinen.Worker")))
        {
            dir = dir.Parent;
        }

        Assert.That(dir, Is.Not.Null, "the repository's root, above the test directory");
        return dir!.FullName;
    }
}
