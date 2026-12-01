using Ilmarinen.Protocol.Responses;
using System.Collections.Generic;
using System;

namespace Ilmarinen.TrayClient;

public enum WorkerReadingKind
{
    /// <summary>The server couldn't be asked, or failed to answer.</summary>
    Unreachable,

    /// <summary>The server has no worker of that name.</summary>
    NoSuchWorker,

    Found
}

/// <summary>What one poll learned about one worker.</summary>
public record WorkerReading
{
    public required string Name { get; init; }
    public required WorkerReadingKind Kind { get; init; }

    /// <summary>Why it is Unreachable.</summary>
    public string? Error { get; init; }

    /// <summary>When Found.</summary>
    public WorkerStatusInfo? Status { get; init; }

    /// <summary>The jobs it is running, each with its run's start time, in the status's order.</summary>
    public IReadOnlyList<JobInfo> Runs { get; init; } = [];
}

/// <summary>One run of a job, named by when it started: a request about it is refused once a later run has taken its place.</summary>
public readonly record struct RunKey(Guid JobId, DateTime StartedAt)
{
    public static RunKey Of(JobInfo job)
    {
        return new RunKey(job.Id, job.StartedAt ?? throw new ArgumentException($"Job {job.Id} has no run: it hasn't started.", nameof(job)));
    }
}
