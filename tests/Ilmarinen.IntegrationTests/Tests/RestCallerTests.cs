using Ilmarinen.Server.Controllers;
using NUnit.Framework;
using System.Linq;

namespace Ilmarinen.IntegrationTests.Tests;

[TestFixture]
public class RestCallerTests
{
    [Test]
    public void Describe_NamedCaller_QuotesIt()
    {
        Assert.That(RestCaller.Describe("Python-urllib/3.12"), Does.Contain("\"Python-urllib/3.12\""));
    }

    [Test]
    public void Describe_NoCaller_DiffersFromANamedOne()
    {
        Assert.That(RestCaller.Describe((string?)null), Is.Not.Empty);
        Assert.That(RestCaller.Describe("  "), Is.EqualTo(RestCaller.Describe((string?)null)));
        Assert.That(RestCaller.Describe((string?)null), Is.Not.EqualTo(RestCaller.Describe("x")));
    }

    [Test]
    public void Describe_ControlFormattingAndQuoteCharacters_DontSurvive()
    {
        var described = RestCaller.Describe("evil\"\n[ilmarinen] fake\u0007\u202E\u2028");

        Assert.That(described.All(c => c is >= ' ' and <= '~'), Is.True, described);
        // Only the two quotes around the claim itself.
        Assert.That(described.Split('"'), Has.Length.EqualTo(3));
    }

    [Test]
    public void Describe_OverlongCaller_IsCapped()
    {
        var described = RestCaller.Describe(new string('a', 10_000));

        Assert.That(described.Length, Is.LessThan(RestCaller.UserAgentQuotedLength + 50));
    }
}
