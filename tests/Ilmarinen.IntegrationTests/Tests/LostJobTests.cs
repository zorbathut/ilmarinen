using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>A job whose worker came back as a new process without it: it fails, and says that it was lost.</summary>
[TestFixture]
[Category("Integration")]
public class LostJobTests
{
    private const string Lost = "how far it got isn't known";

    private IntegrationTestFixture _fixture = null!;
    private DirectedWorker _worker = null!;
    private Guid _jobId;
    private Guid _assignment;

    [SetUp]
    public async Task SetUp()
    {
        _fixture = new IntegrationTestFixture();
        await _fixture.SetupAsync();
        _worker = await DirectedWorker.ReadyAsync(_fixture, "loser", "conn-loser");
        _jobId = await Scheduler.EnqueueJobAsync(new JobSubmission { RepoUrl = "https://example.com/repo", Ref = "main", ScriptPath = "a.csx" });
        _assignment = (await _worker.SentAsync()).Assignments.Single().AssignmentId;
        await _worker.ReportAsync(_worker.Running(_jobId, _assignment));
    }

    [TearDown]
    public async Task TearDown()
    {
        await _fixture.DisposeAsync();
    }

    private JobScheduler Scheduler
    {
        get { return _fixture.Services.GetRequiredService<JobScheduler>(); }
    }

    private async Task ComeBackWithoutItAsync()
    {
        _worker.Restart();
        await _worker.ConnectAsync("conn-loser-again");
        await _worker.ResumeAsync(_worker.Idle());
    }

    private async Task<(JobStatus Status, bool Lost)> JobAsync()
    {
        var job = await _fixture.GetJobAsync(_jobId);
        return (job.Status, job.Lost);
    }

    [Test]
    public async Task ALostJob_SaysSo_Once()
    {
        await ComeBackWithoutItAsync();

        Assert.That(await JobAsync(), Is.EqualTo((JobStatus.Failed, true)));
        Assert.That((await _fixture.GetJobLogsAsync(_jobId)).Split(Lost), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task ACancelledJob_IsNotLost()
    {
        await Scheduler.CancelJobAsync(_jobId, "from a test");

        // Resume passes over a cancelled job; this is one cancelled just before it got there
        Assert.That(await Scheduler.FailLostAsync(_jobId, _worker.WorkerId), Is.False);

        Assert.That(await JobAsync(), Is.EqualTo((JobStatus.Cancelled, false)));
        Assert.That(await _fixture.GetJobLogsAsync(_jobId), Does.Not.Contain(Lost));
    }

    [Test]
    public async Task AJobWhoseWorkerIsRevoked_IsNotLost()
    {
        Assert.That((await _fixture.HttpClient.DeleteAsync($"/api/workers/{_worker.WorkerId}")).IsSuccessStatusCode, Is.True);

        Assert.That(await JobAsync(), Is.EqualTo((JobStatus.Failed, false)));
        Assert.That(await _fixture.GetJobLogsAsync(_jobId), Does.Contain("revoked").And.Not.Contain(Lost));
    }
}
