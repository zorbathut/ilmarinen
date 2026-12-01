using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using System.Collections.Generic;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.TrayClient;

/// <summary>The tray's calls to the server's REST API.</summary>
public class TrayApi
{
    private readonly HttpClient _http;
    private readonly Uri _server;

    /// <param name="server">The server's public URL, as the browser opens it.</param>
    public TrayApi(HttpClient http, Uri server)
    {
        _http = http;
        _server = new Uri(server.AbsoluteUri.TrimEnd('/') + "/");
    }

    public Uri JobPage(Guid jobId)
    {
        return new Uri(_server, $"jobs/{jobId}");
    }

    /// <summary>What the worker of this name is doing, with the jobs it is running. Never throws for the server being unreachable or failing; the reading says so.</summary>
    public async Task<WorkerReading> ReadWorkerAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(new Uri(_server, $"api/workers/status?name={Uri.EscapeDataString(name)}"), cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new WorkerReading { Name = name, Kind = WorkerReadingKind.NoSuchWorker };
            }
            if (!response.IsSuccessStatusCode)
            {
                return Unreachable(name, await DescribeFailureAsync(response, cancellationToken));
            }
            var status = await ReadJsonAsync<WorkerStatusInfo>(response, cancellationToken);

            var runs = new List<JobInfo>();
            foreach (var jobId in status.RunningJobIds)
            {
                using var jobResponse = await _http.GetAsync(new Uri(_server, $"api/jobs/{jobId}"), cancellationToken);
                if (jobResponse.StatusCode == HttpStatusCode.NotFound)
                {
                    // Expected: the job was deleted between the two reads.
                    continue;
                }
                if (!jobResponse.IsSuccessStatusCode)
                {
                    return Unreachable(name, await DescribeFailureAsync(jobResponse, cancellationToken));
                }
                var job = await ReadJsonAsync<JobInfo>(jobResponse, cancellationToken);
                // Expected: the run ended between the two reads. The next reading shows the worker as it is now.
                if (job.Status == JobStatus.Running && job.StartedAt != null)
                {
                    runs.Add(job);
                }
            }
            return new WorkerReading { Name = name, Kind = WorkerReadingKind.Found, Status = status, Runs = runs };
        }
        catch (HttpRequestException ex)
        {
            return Unreachable(name, Describe(ex));
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Unreachable(name, $"timed out ({Describe(ex)})");
        }
    }

    /// <summary>Where the job would go if it were punted now, or null if it has no run to punt any more. Throws <see cref="HttpRequestException"/> as <see cref="PuntAsync"/> does.</summary>
    public async Task<PuntForecastInfo?> ForecastPuntAsync(Guid jobId, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(new Uri(_server, $"api/jobs/{jobId}/punt"), cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(await DescribeFailureAsync(response, cancellationToken));
        }
        return await ReadJsonAsync<PuntForecastInfo>(response, cancellationToken);
    }

    /// <summary>Punts the run that started at <paramref name="run"/>'s time; null when the job is gone, so it has no run to punt. Throws <see cref="HttpRequestException"/> when the server can't be reached, fails, or answers with something else than the tray reads.</summary>
    public async Task<PuntResponse?> PuntAsync(RunKey run, bool force, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(new Uri(_server, $"api/jobs/{run.JobId}/punt"), new PuntRequest { StartedAt = run.StartedAt, Force = force }, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.Conflict))
        {
            throw new HttpRequestException(await DescribeFailureAsync(response, cancellationToken));
        }
        return await ReadJsonAsync<PuntResponse>(response, cancellationToken);
    }

    /// <summary>The exception's message with its inner exceptions', which is where HttpClient says what actually went wrong.</summary>
    public static string Describe(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }
        return string.Join(": ", messages);
    }

    /// <summary>The answer's JSON as <typeparamref name="T"/>; an answer that isn't (a proxy's login page, a server too old for the endpoint) is an <see cref="HttpRequestException"/>, as a failed request is.</summary>
    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken) ?? throw new JsonException("the answer is null");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new HttpRequestException($"the server's answer to {response.RequestMessage?.RequestUri} isn't what the tray reads: {ex.Message}", ex);
        }
    }

    private static WorkerReading Unreachable(string name, string error)
    {
        return new WorkerReading { Name = name, Kind = WorkerReadingKind.Unreachable, Error = error };
    }

    private static async Task<string> DescribeFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return $"the server answered {(int)response.StatusCode} {response.ReasonPhrase} for {response.RequestMessage?.RequestUri}: {body}";
    }
}
