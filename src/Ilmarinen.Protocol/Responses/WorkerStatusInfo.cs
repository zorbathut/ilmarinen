using System.Collections.Generic;
using System;

namespace Ilmarinen.Protocol.Responses;

/// <summary>GET /api/workers/status?name={name}: what one worker is doing, cheap enough to poll. Each running job's details, its run's start time included, are GET /api/jobs/{id}'s.</summary>
public record WorkerStatusInfo
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public bool IsConnected { get; init; }
    public WorkerMode Mode { get; init; }

    /// <summary>Its schedule is closed now (or can't be read), so it is sent no new jobs; false from a server that predates schedules.</summary>
    public bool OffSchedule { get; init; }

    /// <summary>What keeps the worker from new jobs, as its mode judges it: an InUse hold its mode waives isn't one, unlike the reported hold the full worker view shows. Null when nothing does, or it isn't connected.</summary>
    public WorkerHold? EffectiveHold { get; init; }

    /// <summary>The jobs it is running, earliest started first.</summary>
    public IReadOnlyList<Guid> RunningJobIds { get; init; } = [];
}
