using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Worker.Services;
using NUnit.Framework;
using System.Linq;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class DockerSweeperTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DockerOwnerInfo Sibling = new() { PidNamespace = "boot/pid:[1]", Pid = 900, StartTicks = 1 };
    private static readonly DockerOwnerInfo Cli = new() { PidNamespace = "boot/pid:[1]", Pid = 4242, StartTicks = 2 };

    [Test]
    public void CoveredBy_TakesOnlyOldEnoughLeftovers_NotSparedOnes_NorNewerSchemas()
    {
        var request = new DockerLeftoversBulkDelete { CreatedBefore = Cutoff, SparedOwners = [Sibling] };
        DockerLeftover[] leftovers =
        [
            Leftover("old", Cutoff.AddHours(-1), DockerLeftoverReason.UnknownOwner, Cli),
            Leftover("legacy", Cutoff.AddDays(-30), DockerLeftoverReason.Legacy, null),
            Leftover("young", Cutoff.AddHours(1), DockerLeftoverReason.UnknownOwner, Cli),
            Leftover("sibling", Cutoff.AddDays(-1), DockerLeftoverReason.UnknownOwner, Sibling),
            Leftover("newer", Cutoff.AddDays(-1), DockerLeftoverReason.NewerSchema, null),
        ];

        Assert.That(DockerSweeper.CoveredBy(request, leftovers).Select(l => l.Id), Is.EqualTo(new[] { "old", "legacy" }));
    }

    private static DockerLeftover Leftover(string id, DateTimeOffset created, DockerLeftoverReason reason, DockerOwnerInfo? owner)
    {
        return new DockerLeftover { Kind = DockerLeftoverKind.Network, Id = id, Name = id, CreatedAt = created, Reason = reason, Owner = owner };
    }
}
