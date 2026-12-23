using Ilmarinen.Protocol;
using System;

namespace Ilmarinen.Database.Entities;

public class Pipeline
{
    public required Guid Id { get; set; }
    public required string Name { get; set; }
    public required Guid RepositoryId { get; set; }
    public required string DefaultRef { get; set; }
    public required string ScriptPath { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? Schedule { get; set; }
    public DateTime? LastTriggeredAt { get; set; }
    // Null when any worker may run the pipeline's jobs.
    public Guid? MinWorkerPriorityId { get; set; }
    public Priority? MinWorkerPriority { get; set; }
    public required Guid PriorityId { get; set; }
    public Priority? Priority { get; set; }

    // What its jobs are unless their submission says otherwise (Job.Idempotent).
    public bool Idempotent { get; set; }

    public NotificationPolicy NotificationPolicy { get; set; }

    public Repository? Repository { get; set; }
}
