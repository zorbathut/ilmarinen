using Ilmarinen.Protocol;
using Ilmarinen.Worker.Host;
using Ilmarinen.Worker.Presence;
using Ilmarinen.Worker.Services;
using Ilmarinen.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using System.Globalization;
using System;

var serverUrl = Environment.GetEnvironmentVariable("ILMARINEN_SERVER_URL")
    ?? throw new InvalidOperationException(
        "ILMARINEN_SERVER_URL is not set.");
var workerKey = Environment.GetEnvironmentVariable("ILMARINEN_WORKER_KEY")
    ?? throw new InvalidOperationException(
        "ILMARINEN_WORKER_KEY is not set. Register this worker on the server first.");

var workspacePath = Environment.GetEnvironmentVariable("ILMARINEN_WORKSPACE_PATH");
var bundleHash = Environment.GetEnvironmentVariable("ILMARINEN_BUNDLE_HASH");
var metricsInterval = Environment.GetEnvironmentVariable("ILMARINEN_METRICS_INTERVAL_SECONDS") is { } metricsSeconds
    ? double.TryParse(metricsSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
        ? TimeSpan.FromSeconds(seconds)
        : throw new InvalidOperationException($"ILMARINEN_METRICS_INTERVAL_SECONDS must be a number of seconds, 0 to turn metrics off; got '{metricsSeconds}'.")
    : (TimeSpan?)null;
var inUseIdleTime = Environment.GetEnvironmentVariable("ILMARINEN_IN_USE_IDLE_MINUTES") is { } idleMinutes
    ? double.TryParse(idleMinutes, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
        ? TimeSpan.FromMinutes(minutes)
        : throw new InvalidOperationException($"ILMARINEN_IN_USE_IDLE_MINUTES must be a positive number of minutes; got '{idleMinutes}'.")
    : (TimeSpan?)null;
var pruneDanglingImages = Environment.GetEnvironmentVariable("ILMARINEN_PRUNE_DANGLING_IMAGES") is { } prune
    ? bool.TryParse(prune, out var pruneValue)
        ? pruneValue
        : throw new InvalidOperationException($"ILMARINEN_PRUNE_DANGLING_IMAGES must be true or false; got '{prune}'.")
    : (bool?)null;

var config = new WorkerConfig
{
    ServerUrl = serverUrl,
    WorkerKey = workerKey,
    WorkspacePath = workspacePath ?? WorkerConfig.GetDefaultWorkspacePath(),
    BundleHash = bundleHash,
    MetricsInterval = metricsInterval ?? WorkerConfig.DefaultMetricsInterval,
    InUseIdleTime = inUseIdleTime ?? WorkerConfig.DefaultInUseIdleTime,
    PruneDanglingImages = pruneDanglingImages ?? WorkerConfig.DefaultPruneDanglingImages
};

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = WorkerConfig.ShutdownTimeout);

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .Enrich.FromLogContext()
    .CreateLogger();

builder.Services.AddSerilog();

builder.Services.AddSingleton(config);
builder.Services.AddSingleton<WorkspaceManager>();
builder.Services.AddSingleton<IDiskSpace, DriveDiskSpace>();
builder.Services.AddSingleton<IWorkerDiagnostic, DockerWorkerDiagnostic>();
builder.Services.AddSingleton<SleepInhibitor>();
builder.Services.AddSingleton<UpdateSignal>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Logind>(_ => new Logind());
builder.Services.AddSingleton<WorkerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkerService>());
builder.Services.AddSingleton<PresenceReport>();
builder.Services.AddSingleton<PresenceService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PresenceService>());
builder.Services.AddHostedService<SleepWatcher>();

Log.Information("Starting worker {WorkerId}, protocol v{ProtocolVersion} ({ProtocolHash})", config.GetWorkerId(), WorkerProtocol.Version, WorkerProtocol.Hash);
if (config.BundleHash != null)
{
    Log.Information("Running under launcher, bundle: {BundleHash}", config.BundleHash);
}
Log.Information("Connecting to server: {ServerUrl}", config.ServerUrl);
// Every Docker host's compose file set this until the floor moved to the server, and a bundle update doesn't touch them, so refusing to start on it would crash-loop each of those hosts. Remove this once their compose files are updated.
if (Environment.GetEnvironmentVariable("ILMARINEN_MIN_FREE_GB") != null)
{
    Log.Warning("ILMARINEN_MIN_FREE_GB is ignored: the free space a worker keeps is set on its page on the server. Remove it from this host's compose file or .env");
}

var host = builder.Build();
// Resolved before Run(): Run disposes the host's service provider on the way out.
var updateSignal = host.Services.GetRequiredService<UpdateSignal>();
host.Run();

return updateSignal.UpdateRequired ? WorkerExitCodes.UpdateRequired : 0;
