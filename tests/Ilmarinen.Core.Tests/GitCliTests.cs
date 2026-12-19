using Ilmarinen.Worker.Services;
using NUnit.Framework;
using System.IO;
using System;
using static Ilmarinen.Core.Tests.GitTestRepos;

namespace Ilmarinen.Core.Tests;

/// <summary>The git command line as the worker runs it.</summary>
[TestFixture]
public class GitCliTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"gitcli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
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
}
