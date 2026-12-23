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

/// <summary>Whether a job says its steps can safely run twice: where that comes from, and that without it no run is stopped to be run again.</summary>
[TestFixture]
[Category("Integration")]
public class IdempotentTests
{
    private IntegrationTestFixture _fixture = null!;

    [SetUp]
    public async Task SetUp()
    {
        _fixture = new IntegrationTestFixture();
        await _fixture.SetupAsync();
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

    private static JobSubmission Plain(bool? idempotent)
    {
        return new JobSubmission { RepoUrl = "https://example.com/repo", Ref = "main", ScriptPath = "a.csx", Idempotent = idempotent };
    }

    private async Task<bool> IsIdempotentAsync(Guid jobId)
    {
        return (await _fixture.GetJobAsync(jobId)).Idempotent;
    }

    private async Task<Guid> PipelineAsync(string name, bool idempotent)
    {
        var repository = await _fixture.CreateRepositoryAsync(new RepositorySubmission { Name = name, RepoUrl = $"https://example.com/{name}" });
        var pipeline = await _fixture.CreatePipelineAsync(new PipelineSubmission { Name = name, RepositoryId = repository.Id, Ref = "main", ScriptPath = "a.csx", Idempotent = idempotent });
        Assert.That(pipeline.Idempotent, Is.EqualTo(idempotent));
        return pipeline.Id;
    }

    [Test]
    public async Task AJob_IsIdempotentOnlyIfItSaysSo()
    {
        Assert.That(await IsIdempotentAsync(await _fixture.SubmitJobAsync(Plain(null))), Is.False);
        Assert.That(await IsIdempotentAsync(await _fixture.SubmitJobAsync(Plain(false))), Is.False);
        Assert.That(await IsIdempotentAsync(await _fixture.SubmitJobAsync(Plain(true))), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task APipelinesJob_IsWhatThePipelineSays_UnlessTheTriggerSaysOtherwise(bool pipeline)
    {
        var id = await PipelineAsync($"pipeline-{pipeline}", pipeline);

        Assert.That(await IsIdempotentAsync(await _fixture.TriggerPipelineAsync(id)), Is.EqualTo(pipeline));
        Assert.That(await IsIdempotentAsync(await _fixture.TriggerPipelineAsync(id, new PipelineTrigger { Idempotent = !pipeline })), Is.EqualTo(!pipeline));

        await _fixture.UpdatePipelineAsync(id, new PipelineUpdate { Name = "renamed" });
        Assert.That((await _fixture.GetPipelineAsync(id)).Idempotent, Is.EqualTo(pipeline), "an update that doesn't mention it");
        await _fixture.UpdatePipelineAsync(id, new PipelineUpdate { Idempotent = !pipeline });
        Assert.That(await IsIdempotentAsync(await _fixture.TriggerPipelineAsync(id)), Is.EqualTo(!pipeline));
    }

    [Test]
    public async Task ARetry_KeepsWhatTheJobWas_NotWhatItsPipelineSaysNow()
    {
        var id = await PipelineAsync("retried", idempotent: true);
        var jobId = await _fixture.TriggerPipelineAsync(id);
        await Scheduler.CancelJobAsync(jobId, "from a test");
        await _fixture.UpdatePipelineAsync(id, new PipelineUpdate { Idempotent = false });

        Assert.That(await IsIdempotentAsync(await _fixture.RetryJobAsync(jobId)), Is.True);
    }

    [Test]
    public async Task AJobThatIsNot_CantBePunted_ByHandHoweverAsked_NorForSomeoneAtTheMachine()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "once", "conn-once");
        await Scheduler.SetWorkerModeAsync(worker.WorkerId, WorkerMode.PuntWhileInUse);
        var jobId = await Scheduler.EnqueueJobAsync(Plain(null));
        var assignment = (await worker.SentAsync()).Assignments.Single().AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        var started = (await _fixture.GetJobAsync(jobId)).StartedAt!.Value;

        foreach (var force in new[] { false, true })
        {
            Assert.That((await Scheduler.PuntJobAsync(jobId, started, force, "from a test"))!.Status, Is.EqualTo(PuntStatus.NotIdempotent));
        }
        await worker.ReportAsync(worker.Running(jobId, assignment) with { Hold = WorkerHold.InUse });

        Assert.That((await _fixture.GetJobAsync(jobId)).PuntRequested, Is.False);
        Assert.That((await worker.SentAsync()).CancelledJobs, Is.Empty);
    }
}
