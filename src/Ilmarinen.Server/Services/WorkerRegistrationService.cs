using Ilmarinen.Database.Entities;
using Ilmarinen.Database;
using Ilmarinen.Protocol;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Server.Services;

public class WorkerRegistrationService
{
    private readonly IlmarinenDbContext _db;
    private readonly ServerKeyService _serverKey;
    private readonly WorkerRepository _workers;
    private readonly PriorityRepository _priorities;
    private readonly UIEventService _uiEvents;
    private readonly JobScheduler _scheduler;
    private readonly DockerLeftoversService _dockerLeftovers;

    public WorkerRegistrationService(IlmarinenDbContext db, ServerKeyService serverKey, WorkerRepository workers, PriorityRepository priorities, UIEventService uiEvents, JobScheduler scheduler, DockerLeftoversService dockerLeftovers)
    {
        _dockerLeftovers = dockerLeftovers;
        _db = db;
        _serverKey = serverKey;
        _workers = workers;
        _priorities = priorities;
        _uiEvents = uiEvents;
        _scheduler = scheduler;
    }

    public async Task<WorkerRegistrationResult> RegisterWorkerAsync(string name)
    {
        if (!_serverKey.IsEnabled)
        {
            throw new ConfigurationException(
                "Cannot register workers: ILMARINEN_SERVER_KEY is not configured. " +
                "Generate a key with: openssl rand -base64 32");
        }

        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Worker name is required.", nameof(name));

        var exists = await _db.Workers.AnyAsync(w => w.Name == name);
        if (exists)
            throw new ArgumentException($"A worker named '{name}' already exists.");

        // Generate ECDSA keypair for the worker
        using var workerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var workerParams = workerKey.ExportParameters(true);
        var workerPublicKeyBytes = workerKey.ExportSubjectPublicKeyInfo();
        var workerPrivateScalar = workerParams.D!;

        var workerId = Guid.CreateVersion7();
        var now = DateTime.UtcNow;

        var defaultPriority = await _priorities.GetDefaultAsync(PriorityKind.Worker);
        var worker = new Worker
        {
            Id = workerId,
            Name = name,
            PublicKey = workerPublicKeyBytes,
            RegisteredAt = now,
            LastSeen = now,
            PriorityId = defaultPriority.Id
        };
        _db.Workers.Add(worker);
        await PriorityRepository.WritingReferencesAsync(() => _db.SaveChangesAsync());
        _uiEvents.NotifyWorkersChanged();

        // Build combined key: {name}:{guid}:{workerPrivBase64}:{serverPubBase64}
        var workerPrivBase64 = Convert.ToBase64String(workerPrivateScalar);
        var serverPubBase64 = _serverKey.GetPublicKeyBase64();
        var combinedKey = $"{name}:{workerId}:{workerPrivBase64}:{serverPubBase64}";

        return new WorkerRegistrationResult
        {
            WorkerId = workerId,
            WorkerKey = combinedKey
        };
    }

    public async Task RevokeWorkerAsync(Guid workerId)
    {
        var worker = await _db.Workers.FirstOrDefaultAsync(w => w.Id == workerId);
        if (worker == null)
            throw new KeyNotFoundException($"Worker {workerId} not found.");

        // Paused first, so nothing new is dispatched to it from here on, and told to stop its runs while it still has a session to hear that on. The row goes before the session, so a fenced worker can't authenticate a new one in between; its running jobs fail once both are gone.
        await _scheduler.SetWorkerModeAsync(workerId, WorkerMode.Paused);
        await _scheduler.StopRunsBeforeRevokeAsync(workerId);
        _db.Workers.Remove(worker);
        await _db.SaveChangesAsync();
        await _workers.ForgetAsync(workerId);
        _dockerLeftovers.Forget(workerId);
        await _scheduler.FailOrphanedAsync();
        _uiEvents.NotifyWorkersChanged();
    }
}

public record WorkerRegistrationResult
{
    public required Guid WorkerId { get; init; }
    public required string WorkerKey { get; init; }
}
