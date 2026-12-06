using Ilmarinen.Protocol;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>A worker's stored schedule as read back: the schedule, or why it can't be read. Both null mean the worker has none.</summary>
public sealed record StoredSchedule(WorkerSchedule? Schedule, string? Error);

/// <summary>
/// Reads workers' stored schedules, and derives their <see cref="OperatorGate"/>s from their <see cref="OperatorSettings"/>. A stored schedule that no longer parses (its zone has left the runtime's tzdata) counts as closed for good, and is logged once per worker and stored value.
/// </summary>
public sealed class OperatorGates
{
    private readonly ILogger<OperatorGates> _logger;

    // Keyed by everything a parse depends on, so an entry, a failure included, is never stale.
    private readonly ConcurrentDictionary<(string Text, string Zone), StoredSchedule> _parsed = new();
    private readonly ConcurrentDictionary<(Guid WorkerId, string Text, string Zone), bool> _reported = new();

    public OperatorGates(ILogger<OperatorGates> logger)
    {
        _logger = logger;
    }

    public StoredSchedule Read(Guid workerId, OperatorSettings settings)
    {
        if (settings.Schedule is not { } text)
        {
            return new StoredSchedule(null, null);
        }

        var zone = settings.ScheduleTimeZone ?? "";
        var stored = _parsed.GetOrAdd((text, zone), key => Parse(key.Text, key.Zone));
        if (stored.Error != null && _reported.TryAdd((workerId, text, zone), true))
        {
            _logger.LogError("Worker {WorkerId}'s stored schedule \"{Schedule}\" ({Zone}) can't be read, so it takes no new jobs until the schedule is set again: {Error}", workerId, text, zone, stored.Error);
        }
        return stored;
    }

    public OperatorGate Of(Guid workerId, OperatorSettings settings, DateTimeOffset now)
    {
        var paused = settings.Mode == WorkerMode.Paused;
        var stored = Read(workerId, settings);
        if (stored.Error != null)
        {
            return new OperatorGate(paused, OffSchedule: true, WillOpen: false);
        }
        if (stored.Schedule is not { } schedule || schedule.IsOpen(now))
        {
            return new OperatorGate(paused, OffSchedule: false, WillOpen: true);
        }
        return new OperatorGate(paused, OffSchedule: true, WillOpen: schedule.EverOpen);
    }

    private static StoredSchedule Parse(string text, string zone)
    {
        try
        {
            return new StoredSchedule(WorkerSchedule.Parse(text, zone), null);
        }
        catch (InvalidSubmissionException ex)
        {
            return new StoredSchedule(null, ex.Message);
        }
    }
}
