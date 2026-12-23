using Ilmarinen.Protocol;
using NUnit.Framework;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class MirrorIdTests
{
    [TestCase("https://github.com/Org/Repo.git", "https://GITHUB.com/Org/Repo")]
    [TestCase("https://github.com/Org/Repo", "https://x-access-token:secret@github.com/Org/Repo/")]
    [TestCase("git@github.com:Org/Repo.git", "ssh://git@github.com/Org/Repo")]
    [TestCase("git@github.com:Org/Repo.git", "https://github.com/Org/Repo")]
    [TestCase("https://host:443/Org/Repo", "https://host/Org/Repo")]
    [TestCase("ssh://git@host:2222/Org/Repo", "https://host/Org/Repo")]
    public void SpellingsOfOneRepository_ShareAnId(string a, string b)
    {
        Assert.That(MirrorId.Of(a), Is.EqualTo(MirrorId.Of(b)));
    }

    [TestCase("https://github.com/Org/Repo", "https://github.com/org/repo")]
    [TestCase("https://github.com/Org/Repo", "https://gitlab.com/Org/Repo")]
    [TestCase("http://host:3000/Org/Repo", "http://host:4000/Org/Repo")]
    [TestCase("http://host:3000/Org/Repo", "http://host/Org/Repo")]
    public void DifferentRepositories_HaveDifferentIds(string a, string b)
    {
        Assert.That(MirrorId.Of(a), Is.Not.EqualTo(MirrorId.Of(b)));
    }

    /// <summary>The server and every connected worker have to agree on it.</summary>
    [Test]
    public void TheMapping_IsFixed()
    {
        Assert.That(MirrorId.Of("https://github.com/Org/Repo.git"), Is.EqualTo("ef2e624169930ae6"));
    }

    [TestCase("https://user:secret@github.com/Org/Repo.git", "github.com/Org/Repo")]
    [TestCase("https://github.com/Org/Repo?token=secret", "github.com/Org/Repo")]
    [TestCase("git@github.com:Org/Repo.git", "github.com/Org/Repo")]
    [TestCase("/srv/git/repo", "/srv/git/repo")]
    [TestCase("user:secret@github.com:Org/Repo.git", null)]
    [TestCase("user@secret@github.com:Org/Repo.git", null)]
    [TestCase("no idea", null)]
    public void RepositoryName_NeverHasCredentials(string url, string? name)
    {
        Assert.That(MirrorId.RepositoryName(url), Is.EqualTo(name));
    }
}
