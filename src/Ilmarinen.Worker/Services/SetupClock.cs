using Ilmarinen.Protocol;
using System.Collections.Generic;
using System;

namespace Ilmarinen.Worker.Services;

public enum SetupPhase
{
    MakeRoom,
    Fetch,
    LoadScript,
    Checkout
}

/// <summary>Times a run's setup (<see cref="JobSetup"/>), from its construction to <see cref="Finish"/>. Each moment counts for one phase at most, the innermost entered. For one thread at a time.</summary>
public sealed class SetupClock
{
    private readonly TimeProvider _time;
    private readonly long _start;
    private readonly Dictionary<SetupPhase, TimeSpan> _spent = new();
    private SetupPhase? _current;
    private long _currentSince;
    private TimeSpan? _total;

    public SetupClock(TimeProvider time)
    {
        _time = time;
        _start = time.GetTimestamp();
        _currentSince = _start;
    }

    /// <summary>Counts for <paramref name="phase"/> until disposed, then for whichever phase this one interrupted. A phase entered again adds to its time.</summary>
    public IDisposable Enter(SetupPhase phase)
    {
        var outer = _current;
        SwitchTo(phase);
        _spent.TryAdd(phase, TimeSpan.Zero);
        return new Scope(() => SwitchTo(outer));
    }

    /// <summary>The setup is over: the pipeline starts.</summary>
    public void Finish()
    {
        _total = _time.GetElapsedTime(_start);
    }

    /// <summary>The times so far; for a run that never got to <see cref="Finish"/>, the total runs until now.</summary>
    public JobSetup Read()
    {
        return new JobSetup
        {
            TotalSeconds = (_total ?? _time.GetElapsedTime(_start)).TotalSeconds,
            MakeRoomSeconds = Seconds(SetupPhase.MakeRoom),
            FetchSeconds = Seconds(SetupPhase.Fetch),
            LoadScriptSeconds = Seconds(SetupPhase.LoadScript),
            CheckoutSeconds = Seconds(SetupPhase.Checkout)
        };
    }

    private double? Seconds(SetupPhase phase)
    {
        return _spent.TryGetValue(phase, out var spent) ? spent.TotalSeconds : null;
    }

    private void SwitchTo(SetupPhase? next)
    {
        var now = _time.GetTimestamp();
        if (_current is { } current)
        {
            _spent[current] += _time.GetElapsedTime(_currentSince, now);
        }
        _current = next;
        _currentSince = now;
    }

    private sealed class Scope : IDisposable
    {
        private readonly Action _leave;

        public Scope(Action leave)
        {
            _leave = leave;
        }

        public void Dispose()
        {
            _leave();
        }
    }
}
