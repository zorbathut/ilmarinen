namespace Ilmarinen.Protocol;

/// <summary>What the operator has set a worker to do about new jobs, and in <see cref="PuntWhileInUse"/> about the one it is running; in every other mode what it is running carries on. Stored by number, so the values are fixed.</summary>
public enum WorkerMode
{
    /// <summary>Takes new jobs when it says it can.</summary>
    Normal = 0,

    /// <summary>Takes no new jobs, connected or not.</summary>
    Paused = 1,

    /// <summary>Takes new jobs even while it says someone is using its machine, which is advisory; any other hold still holds it.</summary>
    EvenWhileInUse = 2,

    /// <summary>Takes no new jobs while it says someone is using its machine, as in <see cref="Normal"/>, and has the job it is running punted back into the queue the moment someone does.</summary>
    PuntWhileInUse = 3
}
