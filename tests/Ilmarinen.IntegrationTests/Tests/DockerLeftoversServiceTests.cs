using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

[TestFixture]
public class DockerLeftoversServiceTests
{
    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(10);

    private static readonly DockerOwnerInfo HostCli = new() { PidNamespace = "boot/pid:[4026531836]", Pid = 4242, StartTicks = 7777 };
    private static readonly DockerOwnerInfo HostWorker = new() { PidNamespace = "boot/pid:[4026531836]", Pid = 900, StartTicks = 1234 };

    // In a namespace no connected worker is in, such as a dev container's.
    private static readonly DockerOwnerInfo ContainerCli = new() { PidNamespace = "boot/pid:[4026533001]", Pid = 12, StartTicks = 5555 };

    [Test]
    public void SetReport_ReplacesThePreviousOne()
    {
        var (service, sessions, _) = Create();
        var workerId = Guid.NewGuid();
        Connect(sessions, workerId, "conn", 3);

        service.SetReport(workerId, Report("daemon", null, Leftover("a", HostCli)));
        service.SetReport(workerId, Report("daemon", null, Leftover("b", HostCli)));

        Assert.That(service.ViewFor(workerId)!.Leftovers.Select(l => l.Id), Is.EqualTo(new[] { "b" }));
    }

    // A worker in a container can't see into the host's PID namespace, so a host-mode worker's live run looks like a dead one's; the server knows better.
    [Test]
    public void ViewFor_HidesWhatAnotherConnectedWorkerMade()
    {
        var (service, sessions, _) = Create();
        var containerized = Guid.NewGuid();
        var onTheHost = Guid.NewGuid();
        Connect(sessions, containerized, "conn-a", 3);
        Connect(sessions, onTheHost, "conn-b", 3);
        service.SetReport(onTheHost, Report("daemon", HostWorker));

        service.SetReport(containerized, Report("daemon", null, Leftover("live", HostWorker), Leftover("cli", ContainerCli)));

        var view = service.ViewFor(containerized)!;
        Assert.Multiple(() =>
        {
            Assert.That(view.Leftovers.Select(l => l.Id), Is.EqualTo(new[] { "cli" }));
            Assert.That(view.TotalCount, Is.EqualTo(1), "what's hidden isn't counted");
            Assert.That(view.SameDaemonWorkers, Is.EqualTo(new[] { onTheHost }));
        });
    }

    // A worker in that namespace on the same daemon judges its owners itself: alive, it keeps them; dead, it removes them.
    [Test]
    public void ViewFor_HidesWhatWasMadeInTheNamespaceOfAConnectedWorkerOnTheSameDaemon()
    {
        var (service, sessions, _) = Create();
        var containerized = Guid.NewGuid();
        var onTheHost = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        Connect(sessions, containerized, "conn-a", 3);
        Connect(sessions, onTheHost, "conn-b", 3);
        Connect(sessions, elsewhere, "conn-c", 3);
        service.SetReport(onTheHost, Report("daemon", HostWorker));
        service.SetReport(elsewhere, Report("other-daemon", null, Leftover("cli", HostCli)));

        service.SetReport(containerized, Report("daemon", null, Leftover("cli", HostCli)));

        Assert.Multiple(() =>
        {
            Assert.That(service.ViewFor(containerized)!.Leftovers, Is.Empty);
            Assert.That(service.ViewFor(elsewhere)!.Leftovers.Select(l => l.Id), Is.EqualTo(new[] { "cli" }), "a worker on another daemon judges nothing here");
        });
    }

    [Test]
    public async Task RequestDeleteAsync_SomethingNotInTheReport_IsRefusedWithoutAsking()
    {
        var (service, sessions, clients) = Create();
        var workerId = Guid.NewGuid();
        Connect(sessions, workerId, "conn", 3);
        service.SetReport(workerId, Report("daemon", null, Leftover("a", HostCli)));

        var result = await service.RequestDeleteAsync(workerId, new DockerLeftoverRef { Kind = DockerLeftoverKind.Container, Id = "not-reported" });

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DockerLeftoverDeleteStatus.NotALeftover));
            Assert.That(clients.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task RequestDeleteAsync_CompletesWithTheWorkersAnswer()
    {
        var (service, sessions, clients) = Create();
        var workerId = Guid.NewGuid();
        Connect(sessions, workerId, "conn", 3);
        service.SetReport(workerId, Report("daemon", null, Leftover("a", HostCli)));
        var leftover = new DockerLeftoverRef { Kind = DockerLeftoverKind.Network, Id = "a" };
        clients.OnDelete = sent => service.Complete("conn", sent, new DockerLeftoverDeleteResult { Status = DockerLeftoverDeleteStatus.Deleted });

        var result = await service.RequestDeleteAsync(workerId, leftover).WaitAsync(Cap);

        Assert.That(result.Status, Is.EqualTo(DockerLeftoverDeleteStatus.Deleted));
    }

    // The worker may still be deleting when the page gives up waiting; its answer then has nothing to complete.
    [Test]
    public void Complete_WithNothingWaiting_IsDropped()
    {
        var (service, sessions, _) = Create();

        Assert.DoesNotThrow(() => service.Complete("conn", new DockerLeftoverRef { Kind = DockerLeftoverKind.Network, Id = "a" }, new DockerLeftoverDeleteResult { Status = DockerLeftoverDeleteStatus.Deleted }));
    }

    [Test]
    public void RequestDeleteAll_SparesWhatOtherConnectedWorkersMade()
    {
        var (service, sessions, clients) = Create();
        var workerId = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        Connect(sessions, workerId, "conn-a", 3);
        Connect(sessions, sibling, "conn-b", 3);
        service.SetReport(sibling, Report("daemon", HostWorker));

        Assert.That(service.RequestDeleteAll(workerId), Is.True);
        clients.WaitForSends(1);

        var request = clients.BulkRequests.Single();
        Assert.Multiple(() =>
        {
            Assert.That(request.SparedOwners, Is.EqualTo(new[] { HostWorker }));
            Assert.That(request.CreatedBefore, Is.LessThanOrEqualTo(DateTimeOffset.UtcNow - DockerLeftoversService.BulkMinimumAge));
        });
    }

    // A v2 worker would log and drop either message: it doesn't know them.
    [Test]
    public async Task AWorkerBeforeV3_IsSentNoDeletion()
    {
        var (service, sessions, clients) = Create();
        var workerId = Guid.NewGuid();
        Connect(sessions, workerId, "conn", 2);
        service.SetReport(workerId, Report("daemon", null, Leftover("a", HostCli)));

        var single = await service.RequestDeleteAsync(workerId, new DockerLeftoverRef { Kind = DockerLeftoverKind.Network, Id = "a" });
        var all = service.RequestDeleteAll(workerId);

        Assert.Multiple(() =>
        {
            Assert.That(single.Status, Is.EqualTo(DockerLeftoverDeleteStatus.Failed));
            Assert.That(all, Is.False);
            Assert.That(service.Supported(workerId), Is.False);
            Assert.That(clients.Sent, Is.Empty);
        });
    }

    private static (DockerLeftoversService, WorkerSessions, RecordingClients) Create()
    {
        var sessions = new WorkerSessions();
        var clients = new RecordingClients();
        var service = new DockerLeftoversService(sessions, new WorkerMessenger(clients, NullLogger<WorkerMessenger>.Instance), NullLogger<DockerLeftoversService>.Instance);
        return (service, sessions, clients);
    }

    private static void Connect(WorkerSessions sessions, Guid workerId, string connectionId, int protocolVersion)
    {
        var session = new WorkerSession(workerId, connectionId, Guid.NewGuid(), 1) { ProtocolVersion = protocolVersion };
        session.Resumed = true;
        Assert.That(sessions.TryStart(session, out _), Is.True);
    }

    private static DockerLeftoversReport Report(string daemonId, DockerOwnerInfo? reporter, params DockerLeftover[] leftovers)
    {
        return new DockerLeftoversReport { DaemonId = daemonId, Reporter = reporter, SweptAt = DateTimeOffset.UtcNow, Leftovers = leftovers, TotalCount = leftovers.Length };
    }

    private static DockerLeftover Leftover(string id, DockerOwnerInfo owner)
    {
        return new DockerLeftover
        {
            Kind = DockerLeftoverKind.Network,
            Id = id,
            Name = $"ilmarinen-{id}",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            Reason = DockerLeftoverReason.UnknownOwner,
            Owner = owner
        };
    }

    private sealed class RecordingClients : IWorkerClients, IWorkerClient
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        public ConcurrentQueue<DockerLeftoversBulkDelete> BulkRequests { get; } = new();
        public Action<DockerLeftoverRef>? OnDelete { get; set; }

        public IWorkerClient Client(string connectionId)
        {
            return this;
        }

        public void WaitForSends(int count)
        {
            var deadline = DateTime.UtcNow + Cap;
            while (Sent.Count < count)
            {
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the message was never sent");
                Thread.Sleep(10);
            }
        }

        public Task DeleteDockerLeftover(DockerLeftoverRef leftover)
        {
            Sent.Enqueue($"DeleteDockerLeftover {leftover.Id}");
            OnDelete?.Invoke(leftover);
            return Task.CompletedTask;
        }

        public Task DeleteDockerLeftovers(DockerLeftoversBulkDelete request)
        {
            BulkRequests.Enqueue(request);
            Sent.Enqueue("DeleteDockerLeftovers");
            return Task.CompletedTask;
        }

        public Task AssignJob(JobAssignment assignment)
        {
            throw new NotSupportedException();
        }

        public Task CancelJob(string jobId)
        {
            throw new NotSupportedException();
        }

        public Task DeleteMirror(string mirrorId)
        {
            throw new NotSupportedException();
        }

        public Task DeleteWorkspace(string workspaceName)
        {
            throw new NotSupportedException();
        }

        public Task RunDiagnostic()
        {
            throw new NotSupportedException();
        }

        public Task RecheckHost()
        {
            throw new NotSupportedException();
        }
    }
}
