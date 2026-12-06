using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>What an operator has set about a worker taking new jobs: its mode, and its schedule (<see cref="WorkerSchedule"/>) with the zone it is written in, both null for none. Read together from the worker's row, so no query can derive a gate from part of it.</summary>
public sealed record OperatorSettings(WorkerMode Mode, string? Schedule, string? ScheduleTimeZone);

/// <summary>
/// What a worker's operator settings say about new jobs at one instant: whether its mode pauses it, whether its schedule is closed then, and whether a closed schedule will ever open. Derived in one place, <see cref="OperatorGates.Of"/>, so readiness, availability, waking and the views agree on it.
/// </summary>
public sealed record OperatorGate(bool Paused, bool OffSchedule, bool WillOpen)
{
    /// <summary>The worker is sent no new jobs.</summary>
    public bool HoldsBack
    {
        get { return Paused || OffSchedule; }
    }

    /// <summary>Held back only by a closed schedule that will open: the jobs it could take are waiting for it, not stuck.</summary>
    public bool OnlyWaitingForSchedule
    {
        get { return !Paused && OffSchedule && WillOpen; }
    }

    /// <summary>The same gate with the schedule open, to ask whether anything else holds the worker back.</summary>
    public OperatorGate WithScheduleOpen()
    {
        return this with { OffSchedule = false };
    }
}
