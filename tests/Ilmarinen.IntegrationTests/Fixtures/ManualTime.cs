using System;

namespace Ilmarinen.IntegrationTests.Fixtures;

/// <summary>The real clock, which a test can move on. Much of the server stamps by the real clock (a worker's LastSeen, a job's CreatedAt), and this one keeps pace with it, so the gap between such a stamp and now is the real time since plus whatever the test moved. A clock frozen at the real time would instead fall behind those stamps by however long setup took, which on a loaded machine is enough to undo a test's Advance.</summary>
public sealed class ManualTime : TimeProvider
{
    private TimeSpan _offset = TimeSpan.Zero;

    public override DateTimeOffset GetUtcNow()
    {
        return DateTimeOffset.UtcNow + _offset;
    }

    public void Advance(TimeSpan by)
    {
        _offset += by;
    }
}
