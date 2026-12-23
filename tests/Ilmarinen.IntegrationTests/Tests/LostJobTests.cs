using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Metrics;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>A job whose worker came back as a new process without it: it fails, says that it was lost, and what its machine's memory was like at the end.</summary>
[TestFixture]
[Category("Integration")]
public class LostJobTests
{
    private const string Lost = "how far it got isn't known";
    private const string Stalled = "stalled for want of memory";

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

    /// <summary>Two minutes of samples in ten-second chunks, stalled this much.</summary>
    private async Task ReportMetricsAsync(double stalled)
    {
        for (var chunk = 0; chunk < 12; chunk++)
        {
            var samples = Enumerable.Range(0, 5).Select(i => MetricsRecords.Serialize(new SampleRecord { Ts = DateTimeOffset.UtcNow.AddSeconds(-120 + chunk * 10 + i * 2), IntervalSeconds = 2, Phase = "pipeline", Step = "test", Cotenants = 0, Host = new HostFigures { PsiMemFull = stalled } }));
            await _worker.Hub.StreamMetrics(new JobMetricsChunk { JobId = _jobId, AssignmentId = _assignment, SequenceNumber = chunk, Content = string.Join("\n", samples) + "\n", Timestamp = DateTime.UtcNow });
        }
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
    public async Task ALostJob_SaysSo_AndThatItsMachineWasStalled()
    {
        await ReportMetricsAsync(stalled: 80);

        await ComeBackWithoutItAsync();

        Assert.That(await JobAsync(), Is.EqualTo((JobStatus.Failed, true)));
        var log = await _fixture.GetJobLogsAsync(_jobId);
        Assert.That(log.Split(Lost), Has.Length.EqualTo(2), "said once");
        Assert.That(log, Does.Contain(Stalled).And.Contain("80%"));
        Assert.That((await _fixture.GetJobAsync(_jobId)).MemoryStalls!.LastMinute!.Percent, Is.EqualTo(80).Within(0.01));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ALostJobWhoseMachineWasFine_OrUnmeasured_SaysNothingOfMemory(bool measured)
    {
        if (measured)
        {
            await ReportMetricsAsync(stalled: 5);
        }

        await ComeBackWithoutItAsync();

        Assert.That(await JobAsync(), Is.EqualTo((JobStatus.Failed, true)));
        Assert.That(await _fixture.GetJobLogsAsync(_jobId), Does.Contain(Lost).And.Not.Contain(Stalled));
    }

    [Test]
    public async Task ALostJobWhoseMetricsCantBeRead_StillFails_AndItsWorkerComesBack()
    {
        await RenameMetricsTableAsync("JobMetricsBatches", "Elsewhere");
        await ComeBackWithoutItAsync();
        await RenameMetricsTableAsync("Elsewhere", "JobMetricsBatches");

        Assert.That(await _worker.IsReadyAsync(), Is.True);
        Assert.That(await JobAsync(), Is.EqualTo((JobStatus.Failed, true)));
        Assert.That(await _fixture.GetJobLogsAsync(_jobId), Does.Contain(Lost));
    }

    private async Task RenameMetricsTableAsync(string from, string to)
    {
        using var scope = _fixture.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>().Database.ExecuteSqlRawAsync($"ALTER TABLE \"{from}\" RENAME TO \"{to}\"");
    }

    [Test]
    public async Task AMetricsLineThatIsNoRecord_HidesNothingElse()
    {
        await ReportMetricsAsync(stalled: 60);
        await _worker.Hub.StreamMetrics(new JobMetricsChunk { JobId = _jobId, AssignmentId = _assignment, SequenceNumber = 12, Content = "[]\n123\nnonsense\n", Timestamp = DateTime.UtcNow });

        await _worker.ReportAsync(DirectedWorker.Completed(_jobId, _assignment, JobStatus.Success));

        Assert.That((await _fixture.GetJobAsync(_jobId)).MemoryStalls!.LastMinute!.Percent, Is.EqualTo(60).Within(0.01));
    }

    [Test]
    public async Task TheTailOfTheMetrics_IsTheirEnd_AndNoMore()
    {
        await ReportMetricsAsync(stalled: 60);

        using var scope = _fixture.Services.CreateScope();
        var metrics = scope.ServiceProvider.GetRequiredService<JobMetricsRepository>();
        var all = await metrics.GetRecordsAsync(_jobId);
        Assert.That((await metrics.GetTailRecordsAsync(_jobId, 3)).Select(r => r.Ts), Is.EqualTo(all.TakeLast(15).Select(r => r.Ts)));
        Assert.That(await metrics.GetTailRecordsAsync(Guid.NewGuid(), 3), Is.Empty);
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

    [Test]
    public async Task AFinishedJob_SaysHowItsMachineStalled_ARunningOneAndAListDont()
    {
        await ReportMetricsAsync(stalled: 60);
        Assert.That((await _fixture.GetJobAsync(_jobId)).MemoryStalls, Is.Null);

        await _worker.ReportAsync(DirectedWorker.Completed(_jobId, _assignment, JobStatus.Success));

        var job = await _fixture.GetJobAsync(_jobId);
        Assert.That((job.Lost, job.MemoryStalls!.WorstMinute.Step), Is.EqualTo((false, "test")));
        Assert.That(job.MemoryStalls.WorstMinute.Percent, Is.EqualTo(60).Within(0.01));
    }
}
