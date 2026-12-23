using Ilmarinen.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>
/// Ticks on every whole minute, the granularity schedules are written in. Dispatch is driven by events, and a schedule opening is none: a tick that finds a worker's schedule open that wasn't at the last tick (closed then, or not yet set) dispatches, so the worker takes what is waiting within a minute; the first tick, with nothing to compare with, dispatches too. So does each tick while a job waits for a worker other than the free ones that stopped it for disk (<see cref="JobScheduler.HoldsJobForAnotherWorker"/>). Nothing else dispatches, so the tick can't mask a missing event dispatch elsewhere. Waking needs no tick of its own, since its rounds read the schedule afresh. A tick also tells the UI when some worker's schedule has opened or closed, so its badge follows.
/// </summary>
public sealed class WorkerScheduleService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OperatorGates _gates;
    private readonly JobScheduler _scheduler;
    private readonly UIEventService _uiEvents;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkerScheduleService> _logger;

    // Whether each scheduled worker was off schedule at the last tick; null before the first. Ticks may overlap (the timer's, and a direct call): the worst that does is a second notification or dispatch, both harmless.
    private IReadOnlyDictionary<Guid, bool>? _offSchedule;

    public WorkerScheduleService(IServiceScopeFactory scopeFactory, OperatorGates gates, JobScheduler scheduler, UIEventService uiEvents, TimeProvider time, ILogger<WorkerScheduleService> logger)
    {
        _scopeFactory = scopeFactory;
        _gates = gates;
        _scheduler = scheduler;
        _uiEvents = uiEvents;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = _time.GetUtcNow();
                var toNextMinute = TimeSpan.FromTicks(TimeSpan.TicksPerMinute - now.UtcTicks % TimeSpan.TicksPerMinute);
                await Task.Delay(toNextMinute, _time, stoppingToken);
                await TickAsync();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A schedule tick failed");
            }
        }
    }

    /// <summary>One tick: tells the UI if any worker's schedule has opened or closed since the last, and dispatches if one has opened, or a job is being kept for a worker that may no longer be coming.</summary>
    public async Task TickAsync()
    {
        Dictionary<Guid, bool> offSchedule;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
            var scheduled = await db.Workers
                .Where(w => w.Schedule != null)
                .Select(w => new { w.Id, Settings = new OperatorSettings(w.Mode, w.Schedule, w.ScheduleTimeZone) })
                .ToListAsync();
            var now = _time.GetUtcNow();
            offSchedule = scheduled.ToDictionary(w => w.Id, w => _gates.Of(w.Id, w.Settings, now).OffSchedule);
        }

        var previous = _offSchedule;
        _offSchedule = offSchedule;
        if (previous is not { } before)
        {
            _uiEvents.NotifyWorkersChanged();
            await _scheduler.DispatchAsync();
            return;
        }

        if (offSchedule.Any(w => !before.TryGetValue(w.Key, out var off) || off != w.Value))
        {
            _uiEvents.NotifyWorkersChanged();
        }
        if (_scheduler.HoldsJobForAnotherWorker || offSchedule.Any(w => !w.Value && (!before.TryGetValue(w.Key, out var off) || off)))
        {
            await _scheduler.DispatchAsync();
        }
    }
}
