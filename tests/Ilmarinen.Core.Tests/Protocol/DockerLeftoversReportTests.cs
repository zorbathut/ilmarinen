using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Worker.Services;
using NUnit.Framework;
using System.Linq;
using System.Text.Json;
using System;

namespace Ilmarinen.Core.Tests.Protocol;

[TestFixture]
public class DockerLeftoversReportTests
{
    /// <summary>SignalR's default for a hub message, which the server doesn't raise: a report over it would close the worker's connection, on every reconnect.</summary>
    private const int HubMessageLimit = 32 * 1024;

    [TestCase(40)]
    [TestCase(2000)]
    public void Fitting_TheLongestRows_FitInAHubMessage(int nameLength)
    {
        var owner = new DockerOwnerInfo
        {
            PidNamespace = $"{Guid.NewGuid()}/pid:[4026535998]",
            Pid = int.MaxValue,
            StartTicks = long.MaxValue,
            ContainerId = new string('f', 64)
        };
        var leftovers = Enumerable.Range(0, 500).Select(_ => new DockerLeftover
        {
            Kind = DockerLeftoverKind.Container,
            Id = new string('a', 64),
            Name = new string('n', nameLength),
            CreatedAt = DateTimeOffset.UtcNow,
            Reason = DockerLeftoverReason.UnknownOwner,
            Owner = owner,
            MemberCount = int.MaxValue,
            SizeBytes = long.MaxValue
        }).ToList();

        var report = new DockerLeftoversReport
        {
            DaemonId = Guid.NewGuid().ToString(),
            Reporter = owner,
            SweptAt = DateTimeOffset.UtcNow,
            TotalCount = leftovers.Count,
            Leftovers = DockerSweeper.Fitting(leftovers)
        };

        // SignalR's JSON protocol frames the invocation around the argument; a kilobyte covers the envelope.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length + 1024;
        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.LessThan(HubMessageLimit));
            Assert.That(report.Leftovers, Is.Not.Empty, "a long name is shortened, not a reason to show nothing");
        });
    }
}
