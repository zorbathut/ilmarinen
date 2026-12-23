using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Worker.Services;

/// <summary>
/// Watches free disk space while a job runs: records how low it gets, and stops the job (<see cref="Stopping"/>) before it takes free space below the worker's floor, so a runaway build is stopped instead of filling the disk of the machine it runs on.
///
/// Fetching the repository is counted apart (<see cref="EnterFetch"/>): what that takes depends on what mirror the worker happened to have, not on the job's script.
/// </summary>
public sealed class DiskWatch : IAsyncDisposable
{
    // Short: at NVMe write speeds a few seconds is gigabytes, and a read is a statvfs call.
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IDiskSpace _disk;
    private readonly string _path;
    private readonly long _minFreeBytes;
    private readonly ILogger _jobLogger;
    private readonly CancellationTokenSource _stop = new();
    private readonly PeriodicTimer _timer = new(Interval);
    private readonly object _lock = new();
    private long? _baseline;
    private long? _lowest;
    private bool _tripped;

    // While fetching: free space when it began, null if unreadable, and at its lowest since. _baseline and _lowest stand still meanwhile.
    private bool _fetching;
    private long? _fetchBaseline;
    private long? _fetchLowest;
    private long? _fetched;
    private bool _trippedInFetch;
    private Task? _loop;

    /// <param name="jobLogger">Where the reason for a stop is written: the job's own log, which is where whoever reads the failure will look.</param>
    public DiskWatch(IDiskSpace disk, string path, long minFreeBytes, ILogger jobLogger)
    {
        _disk = disk;
        _path = path;
        _minFreeBytes = minFreeBytes;
        _jobLogger = jobLogger;
    }

    /// <summary>Cancelled once free space has fallen below the floor.</summary>
    public CancellationToken Stopping
    {
        get { return _stop.Token; }
    }

    public bool StoppedForDisk
    {
        get
        {
            lock (_lock)
            {
                return _tripped;
            }
        }
    }

    /// <summary>It was stopped while fetching.</summary>
    public bool StoppedInFetch
    {
        get
        {
            lock (_lock)
            {
                return _trippedInFetch;
            }
        }
    }

    /// <summary>How far free space fell during the fetches, each at its lowest; null if there was none, or free space couldn't be read.</summary>
    public long? FetchedBytes
    {
        get
        {
            lock (_lock)
            {
                return _fetched;
            }
        }
    }

    /// <summary>How far free space fell below the baseline at its lowest, leaving out the fetches; null if it was never read.</summary>
    public long? UsedBytes
    {
        get
        {
            lock (_lock)
            {
                return _baseline is { } baseline && _lowest is { } lowest ? Math.Max(0, baseline - lowest) : null;
            }
        }
    }

    /// <summary>Takes the baseline, free space as it stands now, and starts watching.</summary>
    public void Start()
    {
        var reading = _disk.Read(_path);
        lock (_lock)
        {
            _baseline = reading?.FreeBytes;
            _lowest = reading?.FreeBytes;
        }
        Observe(reading);
        _loop = Task.Run(async () =>
        {
            // Ends when disposed, which stops the timer.
            while (await _timer.WaitForNextTickAsync())
            {
                Observe(_disk.Read(_path));
            }
        });
    }

    /// <summary>How much more the job may take now before it is stopped; null if free space can't be read.</summary>
    public long? ReadRoom()
    {
        return _disk.Read(_path)?.FreeBytes - _minFreeBytes;
    }

    /// <summary>Counts what free space falls by as fetched until disposed. Not to be nested.</summary>
    public IDisposable EnterFetch()
    {
        var reading = _disk.Read(_path);
        Observe(reading);
        lock (_lock)
        {
            _fetching = true;
            _fetchBaseline = reading?.FreeBytes;
            _fetchLowest = reading?.FreeBytes;
        }
        return new Fetch(this);
    }

    private void LeaveFetch()
    {
        var reading = _disk.Read(_path);
        Observe(reading);
        lock (_lock)
        {
            _fetching = false;
            if (_fetchBaseline is not { } before || _fetchLowest is not { } lowest)
            {
                return;
            }
            _fetched = (_fetched ?? 0) + Math.Max(0, before - lowest);

            // What the fetch leaves on the disk isn't the script's, so the script goes on from where it stood
            if (reading != null)
            {
                _baseline -= before - reading.FreeBytes;
                _lowest -= before - reading.FreeBytes;
            }
        }
    }

    private sealed class Fetch : IDisposable
    {
        private readonly DiskWatch _watch;

        public Fetch(DiskWatch watch)
        {
            _watch = watch;
        }

        public void Dispose()
        {
            _watch.LeaveFetch();
        }
    }

    /// <summary>One reading. Returns true if it stopped the job.</summary>
    public bool Observe(DiskReading? reading)
    {
        if (reading == null)
        {
            return false;
        }

        lock (_lock)
        {
            if (_fetching)
            {
                _fetchBaseline ??= reading.FreeBytes;
                _fetchLowest = Math.Min(_fetchLowest ?? long.MaxValue, reading.FreeBytes);
            }
            else
            {
                _baseline ??= reading.FreeBytes;
                _lowest = Math.Min(_lowest ?? long.MaxValue, reading.FreeBytes);
            }
            if (reading.FreeBytes >= _minFreeBytes || _tripped)
            {
                return false;
            }
            _tripped = true;
            _trippedInFetch = _fetching;
        }

        _jobLogger.LogError("Free disk space fell to {Free:N0} bytes, below the {Floor:N0} this worker keeps free: stopping the job before it fills the disk", reading.FreeBytes, _minFreeBytes);
        _stop.Cancel();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Dispose();
        if (_loop != null)
        {
            await _loop;
        }
        _stop.Dispose();
    }
}
