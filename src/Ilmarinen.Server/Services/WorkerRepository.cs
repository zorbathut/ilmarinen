using Ilmarinen.Database;
using Ilmarinen.Protocol;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Server.Services;

public class WorkerRepository
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WorkerSessions _sessions;
    private readonly WorkerBundleService _bundles;
    private readonly Wake.WakeStatus _wakeStatus;
    private readonly OperatorGates _gates;
    private readonly TimeProvider _time;

    // Diagnostic state, keyed by worker ID (not connection ID) so it survives reconnects. Cleared on revoke, not disconnect — a reconnecting worker re-pushes its cached diagnostic so the value here is replaced anyway, and keeping it across the brief reconnect window avoids a "no diagnostic" UI flicker.
    private readonly ConcurrentDictionary<Guid, DiagnosticReport> _workerDiagnostics = new();

    // Latest workspace disk usage, keyed by worker ID for the same reason as diagnostics: a reconnect shouldn't blank every size until the worker's next measurement lands. The connection-keyed workspace list still decides which workspaces are shown.
    private readonly ConcurrentDictionary<Guid, WorkspaceUsageReport> _workerUsage = new();

    // Kept across disconnects, like the usage: the last that is known of a sleeping worker's disk.
    private readonly ConcurrentDictionary<Guid, DiskSpaceReport> _workerDisk = new();

    // Workspace deletes the worker refused while its job held the workspace, each with whether it has been sent again since: queued until the worker answers one it was sent. Kept across reconnects, lost with the server.
    private readonly ConcurrentDictionary<Guid, ImmutableDictionary<string, bool>> _queuedDeletes = new();

    public WorkerRepository(IServiceScopeFactory scopeFactory, WorkerSessions sessions, WorkerBundleService bundles, Wake.WakeStatus wakeStatus, OperatorGates gates, TimeProvider time)
    {
        _scopeFactory = scopeFactory;
        _sessions = sessions;
        _bundles = bundles;
        _wakeStatus = wakeStatus;
        _gates = gates;
        _time = time;
    }

    /// <summary>Records an authenticated handshake in the database, and returns whether the worker owes a diagnostic.</summary>
    public async Task<bool> RecordConnectionAsync(Guid workerId, string? ipAddress, int protocolVersion)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var worker = await db.Workers.FirstOrDefaultAsync(w => w.Id == workerId)
            ?? throw new InvalidOperationException($"Worker {workerId} not found in database.");

        worker.LastSeen = DateTime.UtcNow;
        worker.ProtocolVersion = protocolVersion;

        // Keep the previously recorded address if this connection has none — blanking the field for a worker that is connected right now is worse than showing a slightly older address.
        if (ipAddress != null)
        {
            worker.LastIpAddress = ipAddress;
        }

        await db.SaveChangesAsync();
        return worker.DiagnosticOwed;
    }

    /// <summary>Writes whether the worker owes a diagnostic. Caller holds the worker's session lock and updates <see cref="WorkerSessions"/> to match.</summary>
    public async Task SetDiagnosticOwedAsync(Guid workerId, bool owed)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        await db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.DiagnosticOwed, owed));
    }

    public async Task<byte[]?> GetWorkerPublicKeyAsync(Guid workerId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var worker = await db.Workers.FirstOrDefaultAsync(w => w.Id == workerId);
        return worker?.PublicKey;
    }

    /// <summary>Records when the worker was last heard from.</summary>
    public async Task TouchLastSeenAsync(Guid workerId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        await db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LastSeen, DateTime.UtcNow));
    }

    /// <summary>Whether the worker's current session can be handed a job right now, and whether the job should say to take it while someone is using the machine, reading the database for its mode and its running jobs. A worker with no row (revoked) is never ready.</summary>
    public async Task<WorkerReadyCheck> CheckReadyAsync(WorkerSession session)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        var row = await db.Workers
            .Where(w => w.Id == session.WorkerId)
            .Select(w => new { Settings = new OperatorSettings(w.Mode, w.Schedule, w.ScheduleTimeZone), Busy = db.Jobs.Any(j => j.WorkerId == w.Id && j.Status == JobStatus.Running) })
            .FirstOrDefaultAsync();
        return new WorkerReadyCheck(row != null && IsReadyUnder(session, row.Settings.Mode, _gates.Of(session.WorkerId, row.Settings, _time.GetUtcNow()), row.Busy), row?.Settings.Mode == WorkerMode.EvenWhileInUse);
    }

    /// <summary>Readiness from the worker's stored mode and schedule: its operator gate, and the hold it is judged by (<see cref="WorkerReadiness.EffectiveHold"/>).</summary>
    private bool IsReadyUnder(WorkerSession session, WorkerMode mode, OperatorGate gate, bool hasRunningJob)
    {
        return IsReady(session, EffectiveHold(session, mode), gate.HoldsBack, hasRunningJob);
    }

    private static WorkerHold? EffectiveHold(WorkerSession session, WorkerMode mode)
    {
        return WorkerReadiness.EffectiveHold(session.State?.Hold, mode, session.ProtocolVersion);
    }

    private bool IsReady(WorkerSession session, WorkerHold? hold, bool heldByOperator, bool hasRunningJob)
    {
        return WorkerReadiness.IsReady(session, hold, _sessions.DiagnosticOwed(session.WorkerId), heldByOperator, hasRunningJob, _bundles.CurrentHash);
    }

    /// <summary>A connected worker as of one read of the sessions, the database and the clock: everything readiness and availability are decided from. Rank is its priority's.</summary>
    private sealed record ConnectedWorker(WorkerSession Session, string Name, int Rank, OperatorSettings Settings, OperatorGate Gate, bool Busy, WorkerHold? Hold, long? MinFreeSetting, int? ProtocolVersion);

    /// <summary>Every worker with a session, read through the workers table so a revoked worker still holding a connection never appears.</summary>
    private async Task<IReadOnlyList<ConnectedWorker>> GetConnectedWorkersAsync(DateTimeOffset now)
    {
        var sessions = _sessions.All();
        if (sessions.Count == 0)
        {
            return [];
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var workerIds = sessions.Select(s => s.WorkerId).ToList();
        var rows = (await db.Workers
            .Where(w => workerIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name, w.Priority!.Rank, Settings = new OperatorSettings(w.Mode, w.Schedule, w.ScheduleTimeZone), Busy = db.Jobs.Any(j => j.WorkerId == w.Id && j.Status == JobStatus.Running), w.MinFreeBytes, w.ProtocolVersion })
            .ToListAsync()).ToDictionary(w => w.Id);

        return sessions
            .Where(s => rows.ContainsKey(s.WorkerId))
            .Select(s =>
            {
                var row = rows[s.WorkerId];
                return new ConnectedWorker(s, row.Name, row.Rank, row.Settings, _gates.Of(s.WorkerId, row.Settings, now), row.Busy, EffectiveHold(s, row.Settings.Mode), row.MinFreeBytes, row.ProtocolVersion);
            })
            .ToList();
    }

    private bool IsReady(ConnectedWorker w)
    {
        return IsReady(w.Session, w.Hold, w.Gate.HoldsBack, w.Busy);
    }

    /// <summary>Available as UnsatisfiableJobsReport defines it: connected, not held back by its operator or itself, and either ready or running a job.</summary>
    private bool IsAvailable(ConnectedWorker w)
    {
        return IsReady(w) || (w.Busy && !w.Gate.HoldsBack && w.Hold == null);
    }

    /// <summary>Held back only by a closed schedule that will open, and available once it does: what it could take is waiting for it, not stuck.</summary>
    private bool IsWaitingForSchedule(ConnectedWorker w)
    {
        return w.Gate.OnlyWaitingForSchedule && IsAvailable(w with { Gate = w.Gate.WithScheduleOpen() });
    }

    /// <summary>
    /// The ready workers, with the ranks of their priorities and the workspaces they hold, highest first. Ties are ordered arbitrarily. A snapshot: dispatch re-checks each candidate under its lock before assigning.
    /// </summary>
    public async Task<IReadOnlyList<DispatchWorker>> GetReadyWorkersByPriorityAsync()
    {
        return (await GetConnectedWorkersAsync(_time.GetUtcNow()))
            .Where(IsReady)
            .OrderByDescending(w => w.Rank)
            .Select(w => new DispatchWorker(w.Rank, DiskOf(w.Session.WorkerId, w.MinFreeSetting, w.ProtocolVersion)))
            .ToList();
    }

    /// <summary>The workers that are ready, or will be once what they are doing is over: a job, the moments between a job's outcome and saying they are idle (when they are neither ready nor busy), or a host check they owe. What a job can wait for.</summary>
    public async Task<IReadOnlyList<DispatchWorker>> GetReadyOnceIdleAsync()
    {
        return (await GetConnectedWorkersAsync(_time.GetUtcNow()))
            .Where(w => WorkerReadiness.IsReadyOnceIdle(w.Session, w.Hold, diagnosticOwed: false, w.Gate.HoldsBack, _bundles.CurrentHash))
            .Select(w => new DispatchWorker(w.Rank, DiskOf(w.Session.WorkerId, w.MinFreeSetting, w.ProtocolVersion)))
            .ToList();
    }

    /// <summary>The worker as dispatch would see it once the job it runs now is over, or null if it wouldn't be ready even then (offline, paused or off schedule now, held, owing a diagnostic, about to update).</summary>
    public async Task<DispatchWorker?> GetOnceIdleAsync(Guid workerId)
    {
        if (_sessions.ByWorker(workerId) is not { } session)
        {
            return null;
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        var row = await db.Workers
            .Where(w => w.Id == workerId)
            .Select(w => new { Settings = new OperatorSettings(w.Mode, w.Schedule, w.ScheduleTimeZone), w.Priority!.Rank, w.MinFreeBytes, w.ProtocolVersion })
            .FirstOrDefaultAsync();
        if (row == null || !WorkerReadiness.IsReadyOnceIdle(session, EffectiveHold(session, row.Settings.Mode), _sessions.DiagnosticOwed(workerId), _gates.Of(workerId, row.Settings, _time.GetUtcNow()).HoldsBack, _bundles.CurrentHash))
        {
            return null;
        }
        return new DispatchWorker(row.Rank, DiskOf(workerId, row.MinFreeBytes, row.ProtocolVersion));
    }

    /// <summary>What the server last heard of a worker's disk: its free space, the floor it keeps, given the one set for it (<paramref name="minFreeSetting"/>, <c>Workers.MinFreeBytes</c>) and the protocol version it last connected with (<see cref="WorkerFloor.Of"/>), and the workspaces and git mirrors it holds — as listed on its session if it is connected, else as last measured — each with the space deleting it would free.</summary>
    private WorkerDisk DiskOf(Guid workerId, long? minFreeSetting, int? protocolVersion)
    {
        _workerUsage.TryGetValue(workerId, out var usage);
        var session = _sessions.ByWorker(workerId);
        var names = session != null
            ? session.Workspaces.Select(w => w.Name)
            : usage?.WorkspaceSizes.Keys ?? [];
        var held = names.Distinct().ToDictionary(n => n, n => usage?.WorkspaceSizes.GetValueOrDefault(n));
        // By the session's list, like the workspaces: a measurement still names a mirror deleted since, whose space already counts as free
        var mirrorIds = session != null
            ? session.Mirrors?.Select(m => m.Id)
            : usage?.MirrorSizes?.Keys;
        var mirrors = mirrorIds?.Distinct().ToDictionary(id => id, id => usage?.MirrorSizes?.GetValueOrDefault(id)?.FreedBytes);
        var report = _workerDisk.GetValueOrDefault(workerId);
        return new WorkerDisk(workerId, report, WorkerFloor.Of(report, minFreeSetting, protocolVersion), held, mirrors);
    }

    /// <summary>The disks of these workers (<see cref="DiskOf"/>), with the floors set for them read in one query. A worker with no row (revoked) is taken to keep the default.</summary>
    public async Task<IReadOnlyDictionary<Guid, WorkerDisk>> GetDisksAsync(IReadOnlyCollection<Guid> workerIds)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        var ids = workerIds.Distinct().ToList();
        var rows = await db.Workers.Where(w => ids.Contains(w.Id)).Select(w => new { w.Id, w.MinFreeBytes, w.ProtocolVersion }).ToDictionaryAsync(w => w.Id);
        return ids.ToDictionary(id => id, id => rows.TryGetValue(id, out var row) ? DiskOf(id, row.MinFreeBytes, row.ProtocolVersion) : DiskOf(id, null, null));
    }

    /// <summary>Every worker the server has heard about since it started, connected or not, as dispatch sees one: what a need is capped by. One since revoked is left out.</summary>
    public async Task<IReadOnlyList<DispatchWorker>> GetFleetAsync()
    {
        var ids = _workerDisk.Keys.Concat(_workerUsage.Keys).Concat(_sessions.All().Select(s => s.WorkerId)).Distinct().ToList();
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        var rows = await db.Workers.Where(w => ids.Contains(w.Id)).Select(w => new { w.Id, w.Priority!.Rank, w.MinFreeBytes, w.ProtocolVersion }).ToListAsync();
        return rows.Select(w => new DispatchWorker(w.Rank, DiskOf(w.Id, w.MinFreeBytes, w.ProtocolVersion))).ToList();
    }

    /// <summary>
    /// The workers that can take work now or soon: connected, not paused, and either ready or running a job (the definition on UnsatisfiableJobsReport). Decided from the same readiness as dispatch's candidates, so the two can't disagree about which workers are ready.
    /// </summary>
    public async Task<IReadOnlyList<AvailableWorker>> GetAvailableWorkersAsync()
    {
        return (await GetAvailabilityAsync()).Available;
    }

    /// <summary>
    /// The available workers (<see cref="GetAvailableWorkersAsync"/>); from the same read, those waiting only for their schedule to open, with when it does; the workers that only a pause or someone using their machine keeps from being available or waiting; and how many workers are connected at all. A worker both paused and in use is in both lists: either alone would still hold it back.
    /// </summary>
    public async Task<WorkerAvailability> GetAvailabilityAsync()
    {
        var now = _time.GetUtcNow();
        var connected = await GetConnectedWorkersAsync(now);
        return new WorkerAvailability(
            connected.Where(IsAvailable).Select(w => new AvailableWorker(w.Session.WorkerId, w.Rank)).ToList(),
            connected.Where(IsWaitingForSchedule).Select(w => new WaitingWorker(w.Session.WorkerId, w.Rank, OpensIn(w, now))).ToList(),
            HeldBackOnly(connected.Where(w => w.Gate.Paused)),
            HeldBackOnly(connected.Where(w => w.Hold == WorkerHold.InUse)),
            connected.Count);
    }

    // A schedule that will open changes within the week, so a closed one has a next change.
    private TimeSpan OpensIn(ConnectedWorker w, DateTimeOffset now)
    {
        return _gates.Read(w.Session.WorkerId, w.Settings).Schedule!.NextChange(now)!.Value - now;
    }

    /// <summary>Those that would be available, or waiting only for their schedule, without their pause and without someone using their machine; held back for any other reason (stopping, going to sleep), they stay out.</summary>
    private IReadOnlyList<HeldBackWorker> HeldBackOnly(IEnumerable<ConnectedWorker> workers)
    {
        return workers
            .Select(w => w with { Gate = w.Gate with { Paused = false }, Hold = w.Hold == WorkerHold.InUse ? null : w.Hold })
            .Where(w => IsAvailable(w) || IsWaitingForSchedule(w))
            .OrderBy(w => w.Name)
            .Select(w => new HeldBackWorker(w.Name, w.Rank))
            .ToList();
    }

    /// <summary>Every registered worker, connected or not, as waking sees it (<see cref="Wake.WakePlan"/>).</summary>
    public async Task<IReadOnlyList<Wake.WakeWorker>> GetWakeWorkersAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var rows = await db.Workers
            .Select(w => new { w.Id, w.Name, w.Priority!.Rank, Settings = new OperatorSettings(w.Mode, w.Schedule, w.ScheduleTimeZone), w.WakeMacAddress, w.LastSeen, Busy = db.Jobs.Any(j => j.WorkerId == w.Id && j.Status == JobStatus.Running) })
            .ToListAsync();

        var now = _time.GetUtcNow();
        return rows.Select(w =>
        {
            var session = _sessions.ByWorker(w.Id);
            var lastSeen = new DateTimeOffset(DateTime.SpecifyKind(w.LastSeen, DateTimeKind.Utc));
            var gate = _gates.Of(w.Id, w.Settings, now);
            return new Wake.WakeWorker(w.Id, w.Name, w.Rank, gate, w.WakeMacAddress, lastSeen, session != null, session != null && IsReadyUnder(session, w.Settings.Mode, gate, w.Busy), w.Busy);
        }).ToList();
    }

    /// <summary>
    /// Writes the stored priority and nothing else. To change a worker's priority use JobScheduler.SetWorkerPriorityAsync, which keeps the write from racing a dispatch and dispatches afterwards.
    /// </summary>
    public async Task<bool> SetPriorityAsync(Guid workerId, Guid priorityId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        if (!await db.Priorities.AnyAsync(p => p.Id == priorityId && p.Kind == PriorityKind.Worker))
        {
            throw new InvalidSubmissionException($"There is no worker priority {priorityId}.");
        }

        var rows = await PriorityRepository.WritingReferencesAsync(() => db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.PriorityId, priorityId)));

        return rows > 0;
    }

    /// <summary>The worker's stored mode; null if there is no such worker.</summary>
    public async Task<WorkerMode?> GetModeAsync(Guid workerId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        return await db.Workers.Where(w => w.Id == workerId).Select(w => (WorkerMode?)w.Mode).FirstOrDefaultAsync();
    }

    /// <summary>
    /// Writes the stored mode and nothing else. To set a worker's mode use JobScheduler.SetWorkerModeAsync, which keeps the write from racing a dispatch and dispatches afterwards.
    /// </summary>
    public async Task<bool> SetModeAsync(Guid workerId, WorkerMode mode)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var rows = await db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Mode, mode));

        return rows > 0;
    }

    /// <summary>
    /// Writes the stored schedule and nothing else: the text as the schedule gave it back, trimmed, and its zone, or nulls for none. To set a worker's schedule use JobScheduler.SetWorkerScheduleAsync, which validates it, keeps the write from racing a dispatch and dispatches afterwards.
    /// </summary>
    public async Task<bool> SetScheduleAsync(Guid workerId, WorkerSchedule? schedule)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var rows = await db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.Schedule, schedule != null ? schedule.Text : null)
                .SetProperty(w => w.ScheduleTimeZone, schedule != null ? schedule.Zone.Id : null));

        return rows > 0;
    }

    /// <summary>
    /// Writes the floor set for the worker, or null for the server's default, and nothing else. To set it use JobScheduler.SetWorkerMinFreeAsync, which validates it, keeps the write from racing a dispatch and dispatches afterwards.
    /// </summary>
    public async Task<bool> SetMinFreeBytesAsync(Guid workerId, long? bytes)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var rows = await db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.MinFreeBytes, bytes));

        return rows > 0;
    }

    /// <summary>Stores the MAC address the worker's host is woken by, already normalized (<see cref="Wake.MagicPacket.Normalize"/>), or null for none. False if there is no such worker.</summary>
    public async Task<bool> SetWakeMacAddressAsync(Guid workerId, string? mac)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var rows = await db.Workers
            .Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.WakeMacAddress, mac));

        return rows > 0;
    }

    public void SetBundleHash(string connectionId, string? bundleHash)
    {
        var session = _sessions.ByConnection(connectionId);
        if (session != null && bundleHash != null)
        {
            session.BundleHash = bundleHash;
        }
    }

    public string? GetBundleHash(string connectionId)
    {
        return _sessions.ByConnection(connectionId)?.BundleHash;
    }

    public void SetWorkspaces(string connectionId, IReadOnlyList<WorkspaceInfo>? workspaces)
    {
        var session = _sessions.ByConnection(connectionId);
        if (session != null && workspaces != null)
        {
            session.Workspaces = workspaces.ToImmutableList();
        }
    }

    public void SetMirrors(string connectionId, IReadOnlyList<MirrorInfo>? mirrors)
    {
        var session = _sessions.ByConnection(connectionId);
        if (session != null && mirrors != null)
        {
            session.Mirrors = mirrors.ToImmutableList();
        }
    }

    public void SetDiagnostic(Guid workerId, DiagnosticReport report)
    {
        _workerDiagnostics[workerId] = report;
    }

    public DiagnosticReport? GetDiagnostic(Guid workerId)
    {
        _workerDiagnostics.TryGetValue(workerId, out var report);
        return report;
    }

    /// <summary>Drops everything held in memory about a revoked worker. Its connection, if any, is fenced from then on: every call it makes is refused.</summary>
    public async Task ForgetAsync(Guid workerId)
    {
        using (await _sessions.LockAsync(workerId))
        {
            _sessions.Forget(workerId);
            _queuedDeletes.TryRemove(workerId, out _);
        }
        _workerDiagnostics.TryRemove(workerId, out _);
        _workerUsage.TryRemove(workerId, out _);
        _workerDisk.TryRemove(workerId, out _);
    }

    // The queued deletes' callers hold the worker's session lock.

    /// <summary>Queues the delete of a workspace the worker refused while its job held it, to send once the job lets it go.</summary>
    public void QueueDelete(Guid workerId, string name)
    {
        _queuedDeletes[workerId] = QueuedDeletes(workerId).SetItem(name, false);
    }

    /// <summary>The queued deletes not yet sent, of every workspace but <paramref name="held"/>, the one the worker's job still has; marked sent, though they stay queued until answered.</summary>
    public IReadOnlyList<string> TakeQueuedDeletesToSend(Guid workerId, string? held)
    {
        var queued = QueuedDeletes(workerId);
        var due = queued.Where(d => !d.Value && d.Key != held).Select(d => d.Key).ToList();
        _queuedDeletes[workerId] = queued.SetItems(due.Select(name => KeyValuePair.Create(name, true)));
        return due;
    }

    /// <summary>Marks every queued delete unsent: a new connection may not have received what was sent on the last one.</summary>
    public void ResendQueuedDeletes(Guid workerId)
    {
        var queued = QueuedDeletes(workerId);
        _queuedDeletes[workerId] = queued.SetItems(queued.Keys.Select(name => KeyValuePair.Create(name, false)));
    }

    public bool IsDeleteQueued(Guid workerId, string name)
    {
        return QueuedDeletes(workerId).ContainsKey(name);
    }

    public void UnqueueDelete(Guid workerId, string name)
    {
        _queuedDeletes[workerId] = QueuedDeletes(workerId).Remove(name);
    }

    private ImmutableDictionary<string, bool> QueuedDeletes(Guid workerId)
    {
        return _queuedDeletes.GetValueOrDefault(workerId) ?? ImmutableDictionary<string, bool>.Empty;
    }

    /// <summary>Less than this either way is drift, not a change worth dispatching or redrawing for.</summary>
    private const long DiskSpaceChangeBytes = 256L * 1024 * 1024;

    /// <summary>Records the worker's latest free space; returns whether it changed by more than drift (<see cref="DiskSpaceChangeBytes"/>) since the last one that did.</summary>
    public bool SetDiskSpace(Guid workerId, DiskSpaceReport report)
    {
        var changed = false;
        _workerDisk.AddOrUpdate(workerId, _ =>
        {
            changed = true;
            return report;
        }, (_, previous) =>
        {
            changed = Math.Abs(report.FreeBytes - previous.FreeBytes) >= DiskSpaceChangeBytes || report.TotalBytes != previous.TotalBytes || report.MinFreeBytes != previous.MinFreeBytes;
            return changed ? report : previous;
        });
        return changed;
    }

    public void SetWorkspaceUsage(Guid workerId, WorkspaceUsageReport report)
    {
        _workerUsage[workerId] = report;
    }

    public void RemoveWorkspace(string connectionId, string name)
    {
        var session = _sessions.ByConnection(connectionId);
        if (session != null)
        {
            ImmutableInterlocked.Update(ref session.Workspaces, list => list.RemoveAll(ws => ws.Name == name));
        }
    }

    /// <summary>Lists a mirror the worker has made since it last listed them all; nothing if it is listed, or the worker doesn't list its mirrors.</summary>
    public void AddMirror(string connectionId, MirrorInfo mirror)
    {
        var session = _sessions.ByConnection(connectionId);
        if (session != null)
        {
            ImmutableInterlocked.Update(ref session.Mirrors, list => list == null || list.Any(m => m.Id == mirror.Id) ? list : list.Add(mirror));
        }
    }

    public void RemoveMirror(string connectionId, string mirrorId)
    {
        var session = _sessions.ByConnection(connectionId);
        if (session != null)
        {
            ImmutableInterlocked.Update(ref session.Mirrors, list => list?.RemoveAll(m => m.Id == mirrorId));
        }
    }

    public string? FindConnectionIdByWorkerId(Guid workerId)
    {
        return _sessions.ByWorker(workerId)?.ConnectionId;
    }

    public async Task<string?> GetNameAsync(Guid id)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
        return await db.Workers.Where(w => w.Id == id).Select(w => w.Name).FirstOrDefaultAsync();
    }

    private static OperatorSettings SettingsOf(Database.Entities.Worker w)
    {
        return new OperatorSettings(w.Mode, w.Schedule, w.ScheduleTimeZone);
    }

    public async Task<WorkerView?> GetByIdAsync(Guid id)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var w = await db.Workers.Include(x => x.Priority).FirstOrDefaultAsync(x => x.Id == id);
        if (w == null) return null;

        var session = _sessions.ByWorker(w.Id);
        _workerDiagnostics.TryGetValue(w.Id, out var diagnostic);
        _workerUsage.TryGetValue(w.Id, out var usage);

        var currentRuns = await db.Jobs
            .Where(j => j.WorkerId == id && j.Status == JobStatus.Running)
            .Select(j => new CurrentRun(j.Id, j.StartedAt, j.PuntAssignmentId != null && j.PuntAssignmentId == j.AssignmentId, j.Idempotent))
            .ToListAsync();

        var gate = _gates.Of(w.Id, SettingsOf(w), _time.GetUtcNow());
        var isReady = session != null && IsReadyUnder(session, w.Mode, gate, currentRuns.Count > 0);

        return new WorkerView
        {
            Id = w.Id,
            Name = w.Name,
            IsConnected = session != null,
            IsReady = isReady,
            CurrentRuns = currentRuns,
            RegisteredAt = w.RegisteredAt,
            LastSeen = w.LastSeen,
            LastIpAddress = w.LastIpAddress,
            ProtocolVersion = w.ProtocolVersion,
            Priority = PriorityRepository.ToRef(w.Priority!),
            Mode = w.Mode,
            Schedule = w.Schedule,
            ScheduleTimeZone = w.ScheduleTimeZone,
            OffSchedule = gate.OffSchedule,
            ScheduleError = _gates.Read(w.Id, SettingsOf(w)).Error,
            Hold = session?.State?.Hold,
            HoldWaived = session?.State?.Hold != null && EffectiveHold(session, w.Mode) == null,
            SpeaksTooOldAProtocolToTakeJobsWhileInUse = session != null && session.ProtocolVersion < WorkerReadiness.TakesJobsWhileInUseFromVersion,
            WakeMacAddress = w.WakeMacAddress,
            IsWaking = session == null && _wakeStatus.IsWaking(w.Id),
            WakeFailedAt = session == null ? _wakeStatus.FailedAt(w.Id) : null,
            Workspaces = WorkspaceView.Join(session?.Workspaces ?? [], usage, session?.State?.Workspace, QueuedDeletes(id).Keys.ToHashSet()),
            Mirrors = MirrorView.Join(session?.Mirrors, usage),
            MirrorsSizeBytes = usage?.MirrorsSizeBytes,
            UsageMeasured = usage != null,
            DiskSpace = _workerDisk.GetValueOrDefault(id),
            MinFreeBytesSetting = w.MinFreeBytes,
            Diagnostic = diagnostic,
            BundleHash = session?.BundleHash
        };
    }

    /// <summary>What the worker of this name is doing, or null if no worker has it.</summary>
    public async Task<WorkerStatusInfo?> GetStatusByNameAsync(string name)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var w = await db.Workers.Where(x => x.Name == name).OrderBy(x => x.Id).FirstOrDefaultAsync();
        if (w == null)
        {
            return null;
        }

        var session = _sessions.ByWorker(w.Id);
        var running = await db.Jobs
            .Where(j => j.WorkerId == w.Id && j.Status == JobStatus.Running)
            .OrderBy(j => j.StartedAt)
            .ThenBy(j => j.Id)
            .Select(j => j.Id)
            .ToListAsync();

        return new WorkerStatusInfo
        {
            Id = w.Id,
            Name = w.Name,
            IsConnected = session != null,
            Mode = w.Mode,
            OffSchedule = _gates.Of(w.Id, SettingsOf(w), _time.GetUtcNow()).OffSchedule,
            EffectiveHold = session != null ? EffectiveHold(session, w.Mode) : null,
            RunningJobIds = running
        };
    }

    /// <summary>Every worker, or only those of one priority.</summary>
    public async Task<IReadOnlyList<WorkerView>> GetAllAsync(Guid? priorityId = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();

        var workers = await db.Workers
            .Where(w => priorityId == null || w.PriorityId == priorityId)
            .Include(w => w.Priority)
            .OrderBy(w => w.Name)
            .ThenBy(w => w.Id)
            .ToListAsync();

        // Get all currently running jobs to derive CurrentJobs
        var runningJobs = await db.Jobs
            .Where(j => j.Status == JobStatus.Running && j.WorkerId != null)
            .Select(j => new { j.WorkerId, Run = new CurrentRun(j.Id, j.StartedAt, j.PuntAssignmentId != null && j.PuntAssignmentId == j.AssignmentId, j.Idempotent) })
            .ToListAsync();

        var workerToJobs = runningJobs.ToLookup(j => j.WorkerId!.Value, j => j.Run);
        var now = _time.GetUtcNow();

        return workers.Select(w =>
        {
            var session = _sessions.ByWorker(w.Id);
            var gate = _gates.Of(w.Id, SettingsOf(w), now);
            var isReady = session != null && IsReadyUnder(session, w.Mode, gate, workerToJobs[w.Id].Any());
            _workerDiagnostics.TryGetValue(w.Id, out var diagnostic);
            _workerUsage.TryGetValue(w.Id, out var usage);

            return new WorkerView
            {
                Id = w.Id,
                Name = w.Name,
                IsConnected = session != null,
                IsReady = isReady,
                CurrentRuns = workerToJobs[w.Id].ToList(),
                RegisteredAt = w.RegisteredAt,
                LastSeen = w.LastSeen,
                LastIpAddress = w.LastIpAddress,
                ProtocolVersion = w.ProtocolVersion,
                Priority = PriorityRepository.ToRef(w.Priority!),
                Mode = w.Mode,
                Schedule = w.Schedule,
                ScheduleTimeZone = w.ScheduleTimeZone,
                OffSchedule = gate.OffSchedule,
                ScheduleError = _gates.Read(w.Id, SettingsOf(w)).Error,
                Hold = session?.State?.Hold,
                HoldWaived = session?.State?.Hold != null && EffectiveHold(session, w.Mode) == null,
                SpeaksTooOldAProtocolToTakeJobsWhileInUse = session != null && session.ProtocolVersion < WorkerReadiness.TakesJobsWhileInUseFromVersion,
                WakeMacAddress = w.WakeMacAddress,
                IsWaking = session == null && _wakeStatus.IsWaking(w.Id),
                WakeFailedAt = session == null ? _wakeStatus.FailedAt(w.Id) : null,
                Workspaces = WorkspaceView.Join(session?.Workspaces ?? [], usage, session?.State?.Workspace, QueuedDeletes(w.Id).Keys.ToHashSet()),
                Mirrors = MirrorView.Join(session?.Mirrors, usage),
                MirrorsSizeBytes = usage?.MirrorsSizeBytes,
                UsageMeasured = usage != null,
                DiskSpace = _workerDisk.GetValueOrDefault(w.Id),
                MinFreeBytesSetting = w.MinFreeBytes,
                Diagnostic = diagnostic,
                BundleHash = session?.BundleHash
            };
        }).ToList();
    }
}

/// <summary>Whether a worker can be handed a job now, and whether the job should say to take it although someone may be using its machine (its mode says so).</summary>
public record WorkerReadyCheck(bool Ready, bool TakeWhileInUse);

/// <summary>A job a worker is running: when the run started, whether it is being punted, and whether it could be (the job is idempotent).</summary>
public record CurrentRun(Guid JobId, DateTime? StartedAt, bool PuntRequested, bool Idempotent);

/// <summary>An available worker, with the rank of its priority.</summary>
public record AvailableWorker(Guid WorkerId, int Rank);

/// <summary>A worker that would be available but for one thing an operator or a person at its machine can undo, with the rank of its priority.</summary>
public record HeldBackWorker(string Name, int Rank);

/// <summary>A connected worker held back only by its closed schedule, which opens in <see cref="OpensIn"/> as of when it was read, and available once it does; with the rank of its priority.</summary>
public record WaitingWorker(Guid WorkerId, int Rank, TimeSpan OpensIn);

public record WorkerAvailability(IReadOnlyList<AvailableWorker> Available, IReadOnlyList<WaitingWorker> WaitingForSchedule, IReadOnlyList<HeldBackWorker> PausedButOtherwiseAvailable, IReadOnlyList<HeldBackWorker> InUseButOtherwiseAvailable, int Connected);

public record WorkerView
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public bool IsConnected { get; init; }
    public bool IsReady { get; init; }
    public IReadOnlyList<CurrentRun> CurrentRuns { get; init; } = [];

    public IReadOnlyList<Guid> CurrentJobs
    {
        get
        {
            return CurrentRuns.Select(r => r.JobId).ToList();
        }
    }
    public DateTime RegisteredAt { get; init; }
    public DateTime LastSeen { get; init; }
    public string? LastIpAddress { get; init; }

    /// <summary>The worker protocol version the worker last connected with; null if it hasn't connected since versions were recorded.</summary>
    public int? ProtocolVersion { get; init; }

    /// <summary>Behind the server's own protocol version: raising the minimum the server supports past it would lock the worker out.</summary>
    public bool ProtocolBehind
    {
        get { return ProtocolVersion < WorkerProtocol.Version; }
    }
    public required PriorityRef Priority { get; init; }
    public WorkerMode Mode { get; init; }

    public bool IsPaused
    {
        get { return Mode == WorkerMode.Paused; }
    }

    /// <summary>When the worker may be handed new jobs, as its operator wrote it (<see cref="WorkerSchedule"/>), in the wall time of <see cref="ScheduleTimeZone"/>; null for any time.</summary>
    public string? Schedule { get; init; }

    public string? ScheduleTimeZone { get; init; }

    /// <summary>Its schedule is closed now, or can't be read (<see cref="ScheduleError"/>): it is sent no new jobs.</summary>
    public bool OffSchedule { get; init; }

    /// <summary>Why its stored schedule can't be read, if it can't; until it is set again, the worker counts as off schedule.</summary>
    public string? ScheduleError { get; init; }

    /// <summary>Why the worker says it is taking no new jobs, if it is; the server may not hold it to that (<see cref="HoldWaived"/>).</summary>
    public WorkerHold? Hold { get; init; }

    /// <summary>The worker's <see cref="Hold"/> doesn't hold it back: it is someone using its machine, and its mode says to take jobs even so (<see cref="WorkerReadiness.EffectiveHold"/>).</summary>
    public bool HoldWaived { get; init; }

    /// <summary>Its connection speaks a protocol older than the one that lets a worker take a job while someone is using its machine, so its mode can't waive that hold.</summary>
    public bool SpeaksTooOldAProtocolToTakeJobsWhileInUse { get; init; }

    /// <summary>The MAC address the worker's host is woken by, if it can be.</summary>
    public string? WakeMacAddress { get; init; }

    /// <summary>Asleep, and being woken.</summary>
    public bool IsWaking { get; init; }

    /// <summary>Asleep, and didn't wake when last woken, at this time; not counted on until it is next seen.</summary>
    public DateTimeOffset? WakeFailedAt { get; init; }
    public IReadOnlyList<WorkspaceView> Workspaces { get; init; } = [];

    /// <summary>The worker's git mirrors; null when it isn't connected or doesn't list them (before protocol v5), and only their total is known.</summary>
    public IReadOnlyList<MirrorView>? Mirrors { get; init; }

    /// <summary>
    /// Disk space the worker's git mirrors take. Null when not yet measured or unmeasurable.
    /// </summary>
    public long? MirrorsSizeBytes { get; init; }

    /// <summary>
    /// Whether any disk-usage measurement from the worker has arrived yet.
    /// </summary>
    public bool UsageMeasured { get; init; }

    /// <summary>
    /// Whether there is anything to show of its mirrors. By the list where there is one, since a directory with no mirrors in it takes space too; otherwise by the total, where one that couldn't be measured still shows as that.
    /// </summary>
    public bool ShowsMirrors
    {
        get { return Mirrors != null ? Mirrors.Count > 0 : UsageMeasured && MirrorsSizeBytes != 0; }
    }

    /// <summary>The worker's latest report of free space on its workspace filesystem; null until one arrives. Kept while the worker is away, so it may be stale then.</summary>
    public DiskSpaceReport? DiskSpace { get; init; }

    /// <summary>The floor set for the worker on its page, in bytes; null for the server's default.</summary>
    public long? MinFreeBytesSetting { get; init; }

    /// <summary>The floor the worker keeps free (<see cref="WorkerFloor.Of"/>).</summary>
    public long MinFreeBytes
    {
        get { return WorkerFloor.Of(DiskSpace, MinFreeBytesSetting, ProtocolVersion); }
    }

    public WorkerFloorSource MinFreeSource
    {
        get { return WorkerFloor.SourceOf(DiskSpace, MinFreeBytesSetting, ProtocolVersion); }
    }

    /// <summary>Free space is below the floor the worker keeps.</summary>
    public bool LowOnDisk
    {
        get { return DiskSpace != null && DiskSpace.FreeBytes < MinFreeBytes; }
    }

    /// <summary>Of the space in use, what the workspaces and mirrors don't account for: the host's own, and on a containerized worker usually Docker's images and build cache too, which deleting workspaces can't free. It includes any space the filesystem reserves for root, which isn't free to the worker either. Null until both a disk report and a usage measurement have arrived.</summary>
    public long? OtherUseBytes
    {
        get
        {
            if (DiskSpace == null || !UsageMeasured)
            {
                return null;
            }
            var workspaces = Workspaces.Sum(w => w.SizeBytes ?? 0) + (MirrorsSizeBytes ?? 0);
            return Math.Max(0, DiskSpace.TotalBytes - DiskSpace.FreeBytes - workspaces);
        }
    }
    public DiagnosticReport? Diagnostic { get; init; }
    public string? BundleHash { get; init; }

    /// <summary>Kept from every queued job it could take by what else is on its disk (<see cref="DispatchPlan.RoomShortfall"/>), while it is ready or asleep and to be woken; null otherwise.</summary>
    public NoRoomWorker? NoRoom { get; init; }
}

/// <summary>
/// A workspace as the UI shows it: the worker's latest listing joined with its latest disk-usage measurement, which arrives separately and can lag behind.
/// </summary>
public record WorkspaceView
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required DateTimeOffset LastUsed { get; init; }

    /// <summary>
    /// False until a measurement that covers this workspace has arrived.
    /// </summary>
    public bool Measured { get; init; }

    /// <summary>
    /// Disk space deleting the workspace would free. Null when not measured, or when measuring it failed.
    /// </summary>
    public long? SizeBytes { get; init; }

    /// <summary>The running job is using it, as the worker last reported; a delete waits until the job lets it go.</summary>
    public bool InUse { get; init; }

    /// <summary>A delete is waiting for the running job to let it go.</summary>
    public bool DeletePending { get; init; }

    /// <param name="inUse">The workspace the worker's running job is using, if any.</param>
    /// <param name="deleteQueued">The workspaces whose delete waits for the job.</param>
    public static IReadOnlyList<WorkspaceView> Join(IReadOnlyList<WorkspaceInfo> workspaces, WorkspaceUsageReport? usage, string? inUse, IReadOnlySet<string> deleteQueued)
    {
        return workspaces.Select(ws =>
        {
            long? size = null;
            var measured = usage != null && usage.WorkspaceSizes.TryGetValue(ws.Name, out size);
            return new WorkspaceView
            {
                Name = ws.Name,
                Path = ws.Path,
                LastUsed = ws.LastUsed,
                Measured = measured,
                SizeBytes = size,
                InUse = ws.Name == inUse,
                DeletePending = deleteQueued.Contains(ws.Name)
            };
        }).ToList();
    }
}

/// <summary>
/// A git mirror as the UI shows it: the worker's latest listing joined with its latest disk-usage measurement, like <see cref="WorkspaceView"/>.
/// </summary>
public record MirrorView
{
    public required string Id { get; init; }

    /// <summary>The repository it is of; null if the mirror doesn't say.</summary>
    public string? Repository { get; init; }
    public required DateTimeOffset LastUsed { get; init; }

    /// <summary>
    /// False until a measurement that covers this mirror has arrived.
    /// </summary>
    public bool Measured { get; init; }

    /// <summary>
    /// Disk space deleting the mirror would free. Null when not measured, or when measuring it failed.
    /// </summary>
    public long? SizeBytes { get; init; }

    /// <summary>The part of it that workspaces share, which deleting the mirror doesn't free. Null as <see cref="SizeBytes"/> is.</summary>
    public long? SharedBytes { get; init; }

    public static IReadOnlyList<MirrorView>? Join(IReadOnlyList<MirrorInfo>? mirrors, WorkspaceUsageReport? usage)
    {
        return mirrors?.Select(mirror =>
        {
            MirrorSize? size = null;
            var measured = usage?.MirrorSizes?.TryGetValue(mirror.Id, out size) == true;
            return new MirrorView
            {
                Id = mirror.Id,
                Repository = mirror.Repository,
                LastUsed = mirror.LastUsed,
                Measured = measured,
                SizeBytes = size?.FreedBytes,
                SharedBytes = size?.TotalBytes - size?.FreedBytes
            };
        }).ToList();
    }
}
