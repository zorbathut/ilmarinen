using Ilmarinen.Protocol;

namespace Ilmarinen.Server.Services;

/// <summary>
/// What a worker's operator settings say about new jobs: whether its mode pauses it. Derived in one place, <see cref="Of"/>, so readiness, availability and waking agree on it.
/// </summary>
public sealed record OperatorGate(bool Paused)
{
    public static OperatorGate Of(WorkerMode mode)
    {
        return new OperatorGate(mode == WorkerMode.Paused);
    }

    /// <summary>The worker is sent no new jobs.</summary>
    public bool HoldsBack
    {
        get { return Paused; }
    }
}
