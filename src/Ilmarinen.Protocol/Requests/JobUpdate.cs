namespace Ilmarinen.Protocol.Requests;

/// <summary>Client → Server: changes to a job (PUT /api/jobs/{id}): its priorities while it is queued, and whether it is idempotent until it finishes. All that is given changes, or none of it. What the job runs can't be changed.</summary>
public record JobUpdate
{
    /// <summary>A job priority's name; null leaves it as it is.</summary>
    public string? Priority { get; init; }

    /// <summary>A worker priority's name, or "any" to clear the minimum; null leaves it as it is.</summary>
    public string? MinWorkerPriority { get; init; }

    /// <summary>As in <see cref="JobSubmission.Idempotent"/>; null leaves it as it is. Marking a running job punts it at once if its worker punts while in use and someone is using its machine. The mark can't be taken off while the job is being punted.</summary>
    public bool? Idempotent { get; init; }
}
