using Ilmarinen.Cli;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>
/// A cancel says in the job's log where it came from, as a punt does, quoting a REST caller's User-Agent, and only the cancel that actually ends the job says so.
/// </summary>
[TestFixture]
[Category("Integration")]
public class CancelAttributionTests
{
    private const string TestUserAgent = "ilmtest-client/1";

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

    [Test]
    public async Task CancelJob_ViaRest_TheFeedSaysCancelledAndCarriesTheLine_QuotingTheUserAgent()
    {
        var jobId = await SubmitAsync();

        using (var response = await DeleteAsync(jobId, TestUserAgent))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }

        // A follower stops at a terminal status plus what that read gave it. Read after the DELETE has returned, this can't catch the line landing after the status, only its absence.
        using var feed = await _fixture.HttpClient.GetAsync($"/api/jobs/{jobId}/logs/chunks?after=0");
        Assert.That(feed.Headers.GetValues("X-Job-Status").Single(), Is.EqualTo(nameof(JobStatus.Cancelled)));
        var body = await feed.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("[ilmarinen]"));
        Assert.That(body, Does.Contain(TestUserAgent));
    }

    [Test]
    public async Task CancelJob_ViaRest_WithoutUserAgent_StillSaysSo()
    {
        var jobId = await SubmitAsync();

        Assert.That(await _fixture.CancelJobAsync(jobId), Is.True);

        var lines = await ReadLogAsync(jobId);
        Assert.That(lines, Has.Count.EqualTo(1));
        Assert.That(lines[0], Does.Contain("[ilmarinen]"));
        Assert.That(lines[0], Does.Not.Contain("REST API ("), "no claim quoted, not even an empty one");
    }

    [Test]
    public async Task CancelJob_TwiceAtOnce_WritesOneLine()
    {
        var jobId = await SubmitAsync();

        var results = await Task.WhenAll(_fixture.CancelJobAsync(jobId), _fixture.CancelJobAsync(jobId));

        Assert.That(results.Count(r => r), Is.EqualTo(1));
        Assert.That(await ReadLogAsync(jobId), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task CancelJob_AlreadyCancelled_WritesNoSecondLine()
    {
        var jobId = await SubmitAsync();
        Assert.That(await _fixture.CancelJobAsync(jobId), Is.True);

        using (var again = await DeleteAsync(jobId, TestUserAgent))
        {
            Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }

        var lines = await ReadLogAsync(jobId);
        Assert.That(lines, Has.Count.EqualTo(1));
        Assert.That(lines[0], Does.Not.Contain(TestUserAgent));
    }

    [Test]
    public async Task CancelJob_WhileRunning_LineSitsBetweenTheRunsOutputAndItsTeardown()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "cancel-worker", "conn-cancel");
        var jobId = await SubmitAsync();
        var assignment = (await worker.SentAsync()).Assignments.Last(a => a.Id == jobId).AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        await SendLogAsync(worker, jobId, assignment, 1, "run, line one");
        await SendLogAsync(worker, jobId, assignment, 2, "run, line two");

        Assert.That(await _fixture.CancelJobAsync(jobId), Is.True);
        Assert.That((await worker.SentAsync()).CancelledJobs, Is.EqualTo(new[] { jobId.ToString() }));

        // The run keeps writing as it stops, numbering on from where it had got to.
        await SendLogAsync(worker, jobId, assignment, 3, "run, torn down");
        await worker.ReportAsync(DirectedWorker.Completed(jobId, assignment, JobStatus.Cancelled));

        var lines = await ReadLogAsync(jobId);
        Assert.That(lines.Count, Is.EqualTo(4), string.Join("\n", lines));
        Assert.That(lines[0], Does.Contain("run, line one"));
        Assert.That(lines[1], Does.Contain("run, line two"));
        Assert.That(lines[2], Does.Contain("[ilmarinen]"));
        Assert.That(lines[3], Does.Contain("run, torn down"));
        Assert.That((await _fixture.GetJobAsync(jobId)).Status, Is.EqualTo(JobStatus.Cancelled));
    }

    [Test]
    public async Task PuntJob_FromTheCli_LogsTheCliAsTheCaller()
    {
        var worker = await DirectedWorker.ReadyAsync(_fixture, "punt-ua-worker", "conn-punt-ua");
        var jobId = await SubmitAsync();
        var assignment = (await worker.SentAsync()).Assignments.Last(a => a.Id == jobId).AssignmentId;
        await worker.ReportAsync(worker.Running(jobId, assignment));
        var startedAt = (await _fixture.GetJobAsync(jobId)).StartedAt!.Value;

        using var http = CliHttp.Create(new Uri(_fixture.ServerUrl + "/"));
        using (var response = await http.PostAsJsonAsync($"api/jobs/{jobId}/punt", new PuntRequest { StartedAt = startedAt, Force = true }))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        }

        var lines = await ReadLogAsync(jobId);
        Assert.That(lines.Any(l => l.Contains("[ilmarinen]") && l.Contains(CliHttp.UserAgent)), Is.True, string.Join("\n", lines));
    }

    private async Task<HttpResponseMessage> DeleteAsync(Guid jobId, string userAgent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/jobs/{jobId}");
        request.Headers.UserAgent.ParseAdd(userAgent);
        return await _fixture.HttpClient.SendAsync(request);
    }

    private static string Line(string type, string text)
    {
        return System.Text.Json.JsonSerializer.Serialize(new { t = type, d = text, ts = 0 }) + "\n";
    }

    private static async Task SendLogAsync(DirectedWorker worker, Guid jobId, Guid assignmentId, int sequence, string text)
    {
        await worker.Hub.StreamLogs(new LogChunk { JobId = jobId, AssignmentId = assignmentId, SequenceNumber = sequence, Content = Line("o", text), Timestamp = DateTime.UtcNow });
    }

    private async Task<IReadOnlyList<string>> ReadLogAsync(Guid jobId)
    {
        await _fixture.Services.GetRequiredService<LogStreamService>().FlushJobAsync(jobId);
        using var scope = _fixture.Services.CreateScope();
        var chunks = await scope.ServiceProvider.GetRequiredService<JobLogRepository>().GetChunksAsync(jobId, 0, 1000);
        return chunks.Select(c => c.Content.Trim()).ToList();
    }

    private Task<Guid> SubmitAsync()
    {
        return _fixture.Services.GetRequiredService<JobScheduler>().EnqueueJobAsync(new JobSubmission
        {
            Idempotent = true,
            RepoUrl = "/nonexistent/repo",
            Ref = "master",
            ScriptPath = "pipeline.csx"
        });
    }
}
