using Ilmarinen.Server.Hubs;
using Ilmarinen.Server.Services.Wake;
using Ilmarinen.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;

namespace Ilmarinen.Server;

public static class IlmarinenServerExtensions
{
    public static IServiceCollection AddIlmarinenServer(this IServiceCollection services)
    {
        services.AddControllers();
        services.AddSignalR();

        services.AddSingleton<CredentialEncryptionService>();
        services.AddSingleton(_ => new ServerKeyService(Environment.GetEnvironmentVariable("ILMARINEN_SERVER_KEY")));
        services.AddSingleton<WorkerBundleService>();
        services.AddScoped<WorkerRegistrationService>();
        services.AddScoped<JobRepository>();
        services.AddScoped<JobLogRepository>();
        services.AddScoped<JobMetricsRepository>();
        services.AddScoped<RunHistoryRepository>();
        services.AddScoped<MirrorSizeRepository>();
        services.AddSingleton<WorkerSessions>();
        services.AddSingleton<OperatorGates>();
        services.AddSingleton<WorkerRepository>();
        services.AddScoped<ArtifactRepository>();
        services.AddScoped<PipelineRepository>();
        services.AddScoped<PriorityRepository>();
        services.AddScoped<RepositoryRepository>();
        services.AddScoped<SubscriberRepository>();
        services.AddScoped<NotificationRepository>();
        services.AddSingleton<IWorkerClients, HubWorkerClients>();
        services.AddSingleton<WorkerMessenger>();
        services.AddSingleton<DispatchHold>();
        services.AddSingleton<JobScheduler>();
        services.AddSingleton<UIEventService>();
        services.AddSingleton<PriorityRanks>();
        services.AddSingleton<LogSubscriptionService>();
        services.AddSingleton<LogStreamService>();
        services.AddSingleton<WorkspaceDeletionService>();
        services.AddSingleton<DockerLeftoversService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IWakeSender, UdpWakeSender>();
        services.AddSingleton<WakeStatus>();
        services.AddSingleton<WorkerWaker>();
        services.AddScoped<DashboardService>();
        services.AddHostedService<PipelineSchedulerService>();
        services.AddHostedService<NotificationCleanupService>();
        services.AddHostedService<WorkerWakeService>();
        services.AddSingleton<WorkerScheduleService>();
        services.AddHostedService(sp => sp.GetRequiredService<WorkerScheduleService>());

        return services;
    }

    /// <summary>
    /// Maps endpoints accessible on the public port: the REST API controllers, which include the log
    /// feed and its live tail.
    /// </summary>
    public static IEndpointRouteBuilder MapPublicEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapControllers();
        return endpoints;
    }

    /// <summary>
    /// Maps endpoints accessible only on the worker port:
    /// WorkerHub for worker registration and communication,
    /// artifact upload for workers to store build artifacts.
    /// </summary>
    public static IEndpointRouteBuilder MapWorkerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHub<WorkerHub>("/hub/workers");

        // IWorkerHttp.UploadArtifact: part of the worker protocol, so its shape is versioned with the hub's.
        endpoints.MapPost("/hub/workers/jobs/{jobId}/artifacts", async (
            Guid jobId,
            string name,
            HttpRequest request,
            ArtifactRepository artifacts,
            ILogger<ArtifactRepository> logger) =>
        {
            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest("Artifact name is required");

            var contentLength = request.ContentLength ?? 0;

            logger.LogInformation("Receiving artifact {Name} ({Size} bytes) for job {JobId}",
                name, contentLength, jobId);

            var artifact = await artifacts.SaveAsync(
                jobId,
                name,
                contentLength,
                request.Body);

            logger.LogInformation("Artifact saved: {Id} ({Name})", artifact.Id, artifact.Name);

            return Results.Ok(artifact);
        }).DisableAntiforgery()
         .WithMetadata(new DisableRequestSizeLimitAttribute());

        // Bundle serving for launcher-run workers. Unauthenticated by the same reasoning as the artifact upload above (port-gated); integrity comes from the manifest's ECDSA signature, which the launcher verifies with the server public key embedded in its worker key.
        endpoints.MapGet("/hub/workers/bundle/manifest", (WorkerBundleService bundles) =>
        {
            if (!bundles.IsEnabled)
                return Results.NotFound();

            return Results.Json(bundles.GetManifest());
        });

        endpoints.MapGet("/hub/workers/bundle/download", (WorkerBundleService bundles) =>
        {
            if (!bundles.IsEnabled)
                return Results.NotFound();

            return Results.File(bundles.BundlePath!, "application/zip");
        });

        return endpoints;
    }
}
