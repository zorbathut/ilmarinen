using Ilmarinen.Database;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Controllers;
using Ilmarinen.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.IntegrationTests.Fixtures;

public class IntegrationTestFixture : IAsyncDisposable
{
    private IlmarinenWebApplicationFactory _factory = null!;
    private HttpClient _httpClient = null!;
    private IHost? _workerHost;
    private TestWorkerBuilder? _workerBuilder;
    private CancellationTokenSource? _workerCts;
    private readonly List<string> _bundleFiles = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public HttpClient HttpClient => _httpClient;
    public string ServerUrl { get; private set; } = null!;
    public string WorkerUrl { get; private set; } = null!;
    public IServiceProvider Services => _factory.Services;
    public string? WorkerWorkspacePath => _workerBuilder?.WorkspacePath;

    /// <summary>The running worker's own workspace manager, for a deletion no request or job makes at the moment a test needs one.</summary>
    public Ilmarinen.Worker.Services.WorkspaceManager? WorkerWorkspaces
    {
        get { return _workerHost?.Services.GetRequiredService<Ilmarinen.Worker.Services.WorkspaceManager>(); }
    }

    /// <summary>The worker's update-exit flag, captured at worker start because RunAsync disposes the host's service provider when the worker stops — which is precisely the moment drain tests want to read it.</summary>
    public Ilmarinen.Worker.Services.UpdateSignal? WorkerUpdateSignal { get; private set; }

    /// <summary>Completes when the in-process worker host stops — including when the worker stops itself to request a bundle update.</summary>
    public Task? WorkerRunTask { get; private set; }

    /// <summary>The server's clock. Set before SetupAsync to control it; server-side waking reads it.</summary>
    public TimeProvider ServerTime { get; init; } = TimeProvider.System;

    public async Task SetupAsync(string? workerBundlePath = null)
    {
        // Limit concurrent fixtures to avoid exhausting Docker's network address pool. Each fixture may run a job that creates a Docker network.
        await DockerCleanup.NetworkSemaphore.WaitAsync();

        _factory = new IlmarinenWebApplicationFactory { WorkerBundlePath = workerBundlePath, Time = ServerTime };
        await _factory.InitializeAsync();

        _httpClient = _factory.CreateClient();
        ServerUrl = _factory.ServerUrl;
        WorkerUrl = _factory.WorkerUrl;

        // Ensure database is migrated
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        await db.Database.MigrateAsync();

        if (UseStandardPriorities)
        {
            await StandardPriority.SetUpAsync(_factory.Services);
        }
    }

    /// <summary>Whether SetupAsync gives the server <see cref="StandardPriority"/>'s priorities; off, it keeps a fresh install's lone "Default" in each kind. Set before SetupAsync.</summary>
    public bool UseStandardPriorities { get; init; } = true;

    public Task<Guid> PriorityIdAsync(PriorityKind kind, string name)
    {
        return StandardPriority.IdAsync(_factory.Services, kind, name);
    }

    private int _workerCount;

    /// <summary>How often workers started from here on sample a job's resource use; off by default.</summary>
    public TimeSpan WorkerMetricsInterval { get; set; } = TimeSpan.Zero;

    /// <summary>The floor the next worker started keeps free on its disk (<see cref="WorkerDisk"/>), set on the server before it starts, as an operator would set it on its page.</summary>
    public long WorkerMinFreeBytes { get; set; } = FakeDiskSpace.Gb;

    /// <summary>The disk of the worker started last, which a test can fill or empty.</summary>
    public FakeDiskSpace WorkerDisk
    {
        get { return _workerBuilder?.Disk ?? throw new InvalidOperationException("No worker has been started"); }
    }

    public Task<Guid> StartWorkerAsync() => StartWorkerAsync(diagnostic: null, waitForReady: true);

    public async Task<Guid> StartWorkerAsync(Func<IServiceProvider, Ilmarinen.Worker.Services.IWorkerDiagnostic>? diagnostic, bool waitForReady, string? bundleHash = null)
    {
        // Pre-register the worker on the server to get auth credentials
        _workerCount++;
        using var scope = _factory.Services.CreateScope();
        var registrationService = scope.ServiceProvider.GetRequiredService<WorkerRegistrationService>();
        var result = await registrationService.RegisterWorkerAsync($"test-worker-{_workerCount}");
        await scope.ServiceProvider.GetRequiredService<WorkerRepository>().SetMinFreeBytesAsync(result.WorkerId, WorkerMinFreeBytes);

        _workerBuilder = new TestWorkerBuilder(WorkerUrl, result.WorkerKey, diagnostic, bundleHash) { MetricsInterval = WorkerMetricsInterval };
        _workerHost = _workerBuilder.Build();
        WorkerUpdateSignal = _workerHost.Services.GetRequiredService<Ilmarinen.Worker.Services.UpdateSignal>();
        _workerCts = new CancellationTokenSource();

        // Start worker in background
        WorkerRunTask = _workerHost.RunAsync(_workerCts.Token);

        if (waitForReady)
        {
            await WaitForWorkerReadyAsync(_workerBuilder.WorkerId);
        }
        else
        {
            await WaitForWorkerConnectionAsync(_workerBuilder.WorkerId);
        }

        return _workerBuilder.WorkerId;
    }

    /// <summary>A hub as the given connection would see it, for calling its methods directly (see <see cref="DirectedWorker"/>).</summary>
    public Ilmarinen.Server.Hubs.WorkerHub CreateHub(string connectionId)
    {
        return new Ilmarinen.Server.Hubs.WorkerHub(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            _factory.Services.GetRequiredService<ServerKeyService>(),
            _factory.Services.GetRequiredService<WorkerBundleService>(),
            _factory.Services.GetRequiredService<UIEventService>(),
            _factory.Services.GetRequiredService<WorkerMessenger>(),
            _factory.Services.GetRequiredService<WorkerSessions>(),
            _factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Ilmarinen.Server.Hubs.WorkerHub>>())
        {
            Context = new FakeHubCallerContext(connectionId)
        };
    }

    public WorkerConnectionControl Connections => _factory.Services.GetRequiredService<WorkerConnectionControl>();

    public RecordingWorkerClients WorkerClients => _factory.Services.GetRequiredService<RecordingWorkerClients>();

    /// <summary>Drops the transport of the worker's current connection, leaving the server's state as it was.</summary>
    public void DropWorkerConnection(Guid workerId)
    {
        var connectionId = _factory.Services.GetRequiredService<WorkerRepository>().FindConnectionIdByWorkerId(workerId)
            ?? throw new InvalidOperationException($"Worker {workerId} is not connected");
        Connections.Abort(connectionId);
    }

    /// <summary>What the server has sent a connection, once everything already queued for it has gone out.</summary>
    public async Task<RecordingWorkerClient> SentToAsync(string connectionId)
    {
        await _factory.Services.GetRequiredService<WorkerMessenger>().DrainedAsync(connectionId);
        return _factory.Services.GetRequiredService<RecordingWorkerClients>().SentTo(connectionId);
    }

    /// <summary>Assigns a queued job to the worker's current process, the state a dispatch would leave it in, and returns the assignment.</summary>
    public async Task<Guid> StartJobOnWorkerAsync(Guid jobId, DirectedWorker worker)
    {
        using var scope = _factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<JobRepository>();
        var assignmentId = Guid.NewGuid();
        if (!await jobs.AssignAsync(jobId, worker.WorkerId, assignmentId, worker.InstanceId))
        {
            throw new InvalidOperationException($"Job {jobId} isn't queued");
        }
        return assignmentId;
    }

    /// <summary>
    /// Waits until the worker has connected and authenticated (does not require Ready).
    /// Useful for tests of the not-ready path.
    /// </summary>
    public async Task WaitForWorkerConnectionAsync(Guid workerId, int timeoutMs = 30000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            using var scope = _factory.Services.CreateScope();
            var workers = scope.ServiceProvider.GetRequiredService<WorkerRepository>();
            if (workers.FindConnectionIdByWorkerId(workerId) != null)
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Worker {workerId} did not connect within {timeoutMs}ms");
    }

    /// <summary>
    /// Waits until the server has observed the worker going away.
    /// </summary>
    public async Task WaitForWorkerDisconnectAsync(Guid workerId, int timeoutMs = 30000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            using var scope = _factory.Services.CreateScope();
            var workers = scope.ServiceProvider.GetRequiredService<WorkerRepository>();
            if (workers.FindConnectionIdByWorkerId(workerId) == null)
            {
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Worker {workerId} did not disconnect within {timeoutMs}ms");
    }

    /// <summary>
    /// Waits until the worker is connected, has reported its diagnostic, and is Ready.
    /// Default timeout includes time for the diagnostic to pull alpine and run a container.
    /// </summary>
    public async Task WaitForWorkerReadyAsync(Guid workerId, int timeoutMs = 60000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        WorkerView? view = null;

        while (DateTime.UtcNow < deadline)
        {
            using var scope = _factory.Services.CreateScope();
            var workers = scope.ServiceProvider.GetRequiredService<WorkerRepository>();

            view = await workers.GetByIdAsync(workerId);
            if (view != null && view.IsReady)
            {
                return;
            }

            await Task.Delay(100);
        }

        // The last thing the server knew, because "did not become Ready" alone can't tell a worker that never connected from one whose diagnostic failed.
        throw new TimeoutException(
            $"Worker {workerId} did not become Ready within {timeoutMs}ms (connected: {view?.IsConnected}, diagnostic: {view?.Diagnostic?.Status.ToString() ?? "none"} - {view?.Diagnostic?.Summary})");
    }

    public async Task<Guid> SubmitJobAsync(JobSubmission submission)
    {
        var response = await _httpClient.PostAsJsonAsync("/api/jobs", submission, JsonOptions);
        await EnsureSuccessAsync(response);

        var result = await response.Content.ReadFromJsonAsync<JobSubmissionResult>(JsonOptions);
        return result!.Id;
    }

    public async Task<Guid> RetryJobAsync(Guid jobId)
    {
        var response = await _httpClient.PostAsync($"/api/jobs/{jobId}/retry", null);
        await EnsureSuccessAsync(response);

        var result = await response.Content.ReadFromJsonAsync<JobSubmissionResult>(JsonOptions);
        return result!.Id;
    }

    public async Task<JobInfo> GetJobAsync(Guid jobId)
    {
        var response = await _httpClient.GetAsync($"/api/jobs/{jobId}");
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<JobInfo>(JsonOptions))!;
    }

    public async Task<JobInfo> WaitForJobCompletionAsync(Guid jobId, int timeoutMs = 120000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            var job = await GetJobAsync(jobId);

            if (job.Status is JobStatus.Success or JobStatus.Failed or JobStatus.Cancelled)
            {
                if (job.Status == JobStatus.Failed)
                {
                    var logs = await GetJobLogsAsync(jobId);
                    Console.WriteLine($"=== JOB LOGS FOR FAILED JOB {jobId} ===");
                    Console.WriteLine(string.IsNullOrEmpty(logs) ? "(no logs)" : logs);
                    Console.WriteLine("=== END JOB LOGS ===");
                }
                return job;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"Job {jobId} did not complete within {timeoutMs}ms");
    }

    public async Task<bool> CancelJobAsync(Guid jobId)
    {
        var response = await _httpClient.DeleteAsync($"/api/jobs/{jobId}");
        return response.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<ArtifactInfo>> GetArtifactsAsync(Guid jobId)
    {
        var response = await _httpClient.GetAsync($"/api/jobs/{jobId}/artifacts");
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<List<ArtifactInfo>>(JsonOptions))!;
    }

    public async Task<HttpResponseMessage> DownloadJobLogAsync(Guid jobId)
    {
        return await _httpClient.GetAsync($"/api/jobs/{jobId}/logs/download");
    }

    public async Task<byte[]> DownloadArtifactAsync(Guid jobId, Guid artifactId)
    {
        var response = await _httpClient.GetAsync($"/api/jobs/{jobId}/artifacts/{artifactId}/download");
        await EnsureSuccessAsync(response);

        return await response.Content.ReadAsByteArrayAsync();
    }

    public async Task<RepositoryInfo> CreateRepositoryAsync(RepositorySubmission submission)
    {
        var response = await _httpClient.PostAsJsonAsync("/api/repositories", submission, JsonOptions);
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<RepositoryInfo>(JsonOptions))!;
    }

    public async Task<RepositoryInfo> GetRepositoryAsync(Guid id)
    {
        var response = await _httpClient.GetAsync($"/api/repositories/{id}");
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<RepositoryInfo>(JsonOptions))!;
    }

    public async Task<RepositoryInfo> UpdateRepositoryAsync(Guid id, RepositoryUpdate update)
    {
        var response = await _httpClient.PutAsJsonAsync($"/api/repositories/{id}", update, JsonOptions);
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<RepositoryInfo>(JsonOptions))!;
    }

    public async Task<PipelineInfo> CreatePipelineAsync(PipelineSubmission submission)
    {
        var response = await _httpClient.PostAsJsonAsync("/api/pipelines", submission, JsonOptions);
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<PipelineInfo>(JsonOptions))!;
    }

    public async Task<PipelineInfo> GetPipelineAsync(Guid id)
    {
        var response = await _httpClient.GetAsync($"/api/pipelines/{id}");
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<PipelineInfo>(JsonOptions))!;
    }

    public async Task<List<PipelineInfo>> GetAllPipelinesAsync()
    {
        var response = await _httpClient.GetAsync("/api/pipelines");
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<List<PipelineInfo>>(JsonOptions))!;
    }

    public async Task<Guid> TriggerPipelineAsync(Guid id, PipelineTrigger? trigger = null)
    {
        var response = await _httpClient.PostAsJsonAsync($"/api/pipelines/{id}/trigger", trigger, JsonOptions);
        await EnsureSuccessAsync(response);

        var result = await response.Content.ReadFromJsonAsync<JobSubmissionResult>(JsonOptions);
        return result!.Id;
    }

    public async Task<PipelineInfo> UpdatePipelineAsync(Guid id, PipelineUpdate update)
    {
        var response = await _httpClient.PutAsJsonAsync($"/api/pipelines/{id}", update, JsonOptions);
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<PipelineInfo>(JsonOptions))!;
    }

    public async Task<bool> DeletePipelineAsync(Guid id)
    {
        var response = await _httpClient.DeleteAsync($"/api/pipelines/{id}");
        return response.IsSuccessStatusCode;
    }

    public async Task<SubscriberInfo> RegisterSubscriberAsync(SubscriberRegistration registration)
    {
        var response = await _httpClient.PostAsJsonAsync("/api/subscribers", registration, JsonOptions);
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<SubscriberInfo>(JsonOptions))!;
    }

    public async Task<SubscriberInfo> GetSubscriberAsync(Guid id)
    {
        var response = await _httpClient.GetAsync($"/api/subscribers/{id}");
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<SubscriberInfo>(JsonOptions))!;
    }

    public async Task SubscriberHeartbeatAsync(Guid id)
    {
        var response = await _httpClient.PostAsync($"/api/subscribers/{id}/heartbeat", null);
        await EnsureSuccessAsync(response);
    }

    public async Task<List<JobNotification>> PullNotificationsAsync(Guid subscriberId, int limit = 10)
    {
        var response = await _httpClient.PostAsync(
            $"/api/subscribers/{subscriberId}/notifications?limit={limit}", null);
        await EnsureSuccessAsync(response);

        return (await response.Content.ReadFromJsonAsync<List<JobNotification>>(JsonOptions))!;
    }

    public async Task AcknowledgeNotificationsAsync(Guid subscriberId, List<Guid> notificationIds)
    {
        var response = await _httpClient.PostAsJsonAsync(
            $"/api/subscribers/{subscriberId}/notifications/ack", notificationIds, JsonOptions);
        await EnsureSuccessAsync(response);
    }

    public async Task<List<JobNotification>> WaitForNotificationsAsync(
        Guid subscriberId, int expectedCount = 1, int timeoutMs = 30000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            var notifications = await PullNotificationsAsync(subscriberId);
            if (notifications.Count >= expectedCount)
                return notifications;

            await Task.Delay(500);
        }

        throw new TimeoutException(
            $"Expected {expectedCount} notification(s) for subscriber {subscriberId} within {timeoutMs}ms");
    }

    public async Task StopWorkerAsync(bool preserveIdentity = false)
    {
        if (_workerCts != null)
        {
            await _workerCts.CancelAsync();
            _workerCts.Dispose();
            _workerCts = null;
        }

        if (_workerHost != null)
        {
            // RunAsync disposes the host when the worker stops itself (e.g. the update drain), so both calls may face a disposed host. The wait matches the worker's own ShutdownTimeout: cut shorter, a worker stopped mid-job would be killed before it could tear its containers down, which is the thing these tests are checking.
            try
            {
                await _workerHost.StopAsync(TimeSpan.FromSeconds(30));
            }
            catch (ObjectDisposedException) { }
            try
            {
                _workerHost.Dispose();
            }
            catch (ObjectDisposedException) { }
            _workerHost = null;

            // A stopped host doesn't mean the server has handled the disconnect yet; until it has, the old connection can still read as connected and Ready.
            await WaitForWorkerDisconnectAsync(_workerBuilder!.WorkerId);
        }

        if (!preserveIdentity)
        {
            _workerBuilder?.Cleanup();
            _workerBuilder = null;
        }
    }

    /// <summary>
    /// Restart a worker with the same identity after StopWorkerAsync(preserveIdentity: true).
    /// </summary>
    public async Task<Guid> RestartWorkerAsync()
    {
        if (_workerBuilder == null)
            throw new InvalidOperationException(
                "No preserved worker identity. Call StopWorkerAsync(preserveIdentity: true) first.");

        _workerHost = _workerBuilder.Build();
        WorkerUpdateSignal = _workerHost.Services.GetRequiredService<Ilmarinen.Worker.Services.UpdateSignal>();
        _workerCts = new CancellationTokenSource();
        WorkerRunTask = _workerHost.RunAsync(_workerCts.Token);
        await WaitForWorkerReadyAsync(_workerBuilder.WorkerId);
        return _workerBuilder.WorkerId;
    }

    /// <summary>
    /// Restart the server on the same ports with a different (or no) worker bundle — the production "server deploy" event.
    /// </summary>
    public async Task RestartServerAsync(string? workerBundlePath)
    {
        await _factory.RestartServerAsync(workerBundlePath);
    }

    /// <summary>
    /// Writes a fake bundle file and returns its path and SHA-256 hex hash. The server never inspects bundle content — it only hashes, signs, and serves it — so arbitrary bytes suffice for tests. The file is deleted on fixture disposal.
    /// </summary>
    public async Task<(string Path, string Hash)> CreateBundleFileAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ilmarinen-test-bundle-{Guid.NewGuid():N}.zip");
        var content = Guid.NewGuid().ToByteArray();
        await File.WriteAllBytesAsync(path, content);
        _bundleFiles.Add(path);
        return (path, Convert.ToHexString(SHA256.HashData(content)));
    }

    /// <summary>Registers a bundle file created before SetupAsync (the server hashes its bundle at startup) for disposal-time cleanup.</summary>
    public void TrackBundleFile(string path)
    {
        _bundleFiles.Add(path);
    }

    /// <summary>
    /// Poll until the job reaches the expected status.
    /// </summary>
    public async Task<JobInfo> WaitForJobStatusAsync(Guid jobId, JobStatus expected, int timeoutMs = 30000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            var job = await GetJobAsync(jobId);
            if (job.Status == expected)
                return job;

            await Task.Delay(500);
        }

        var finalJob = await GetJobAsync(jobId);
        throw new TimeoutException(
            $"Job {jobId} did not reach status {expected} within {timeoutMs}ms (current: {finalJob.Status})");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // The server and its database container must go even when stopping the worker fails, e.g. because a failed server restart left nothing to confirm the disconnect against.
            try
            {
                await StopWorkerAsync();
            }
            finally
            {
                _httpClient?.Dispose();
                await _factory.DisposeAsync();
            }

            foreach (var bundleFile in _bundleFiles)
            {
                try
                {
                    File.Delete(bundleFile);
                }
                catch (IOException)
                {
                    // Cleanup only; the OS temp dir is the backstop
                }
            }
        }
        finally
        {
            DockerCleanup.NetworkSemaphore.Release();
        }
    }

    public async Task<string> GetJobLogsAsync(Guid jobId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        var chunks = await db.JobLogChunks
            .Where(c => c.JobId == jobId)
            .OrderBy(c => c.SequenceNumber)
            .Select(c => c.Content)
            .ToListAsync();

        // Decode the stored NDJSON so a failed job's dump reads like the build output, keeping a marker on stderr since that distinction is usually the point.
        return string.Concat(chunks
            .SelectMany(LogChunkParser.ParseEntries)
            .Select(e => e.Type == "e" ? $"[stderr] {e.Data}" : e.Data));
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} {response.StatusCode}: {body}");
        }
    }
}
