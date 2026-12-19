using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Worker.Services;

/// <summary>
/// Collects log output from pipeline execution and streams it to the server via SignalR, batching small writes into chunks to reduce network overhead. Chunks that can't be sent are buffered by the BufferedHubSender for replay on reconnection.
/// </summary>
public class LogCollector
{
    private readonly Guid _jobId;
    private readonly Guid _assignmentId;
    private readonly BufferedHubSender _sender;
    private readonly ILogger _logger;
    private readonly StringBuilder _buffer = new();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _drained = new();

    // Under _lock, as is everything below: a send registers here in the same step that takes its chunk, so FlushAsync, which collects these under the lock too, can't miss one that is still on its way.
    private readonly List<Task> _pendingFlushes = new();
    private int _sequenceNumber;
    private DateTime _lastFlush = DateTime.UtcNow;
    private bool _flushArmed;
    private bool _draining;

    private const int FlushBytes = 4096;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(100);

    private readonly record struct Chunk(int Sequence, string Content);

    public LogCollector(Guid jobId, Guid assignmentId, BufferedHubSender sender, ILogger logger)
    {
        _jobId = jobId;
        _assignmentId = assignmentId;
        _sender = sender;
        _logger = logger;
    }

    /// <summary>
    /// Write a log entry. Type is "o" for stdout, "e" for stderr, "m" for metadata.
    /// </summary>
    public void Write(string type, string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        var entry = JsonSerializer.Serialize(new
        {
            t = type,
            d = data,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        // The draining check has to happen under the lock: a writer that passed an unlocked check while FlushAsync drains would leave bytes in _buffer that nothing ever sends.
        bool dropped;
        Chunk? due = null;
        TaskCompletionSource? sent = null;
        TimeSpan? flushIn = null;
        lock (_lock)
        {
            dropped = _draining;
            if (!dropped)
            {
                _buffer.AppendLine(entry);
                var elapsed = DateTime.UtcNow - _lastFlush;
                if (_buffer.Length >= FlushBytes || elapsed >= FlushInterval)
                {
                    due = TakeLocked();
                    sent = RegisterLocked();
                }
                else if (!_flushArmed)
                {
                    // Nothing may come along to push this out (the job may be about to hang), so it goes by itself once the interval is up
                    _flushArmed = true;
                    flushIn = FlushInterval - elapsed;
                    sent = RegisterLocked();
                }
            }
        }

        if (dropped)
        {
            _logger.LogWarning("Log write for job {JobId} arrived after the final flush and was dropped: {Data}", _jobId, data);
            return;
        }

        if (due is { } chunk)
        {
            _ = CompleteAsync(sent!, SendChunkAsync(chunk));
        }
        else if (flushIn is { } delay)
        {
            _ = CompleteAsync(sent!, FlushLaterAsync(delay));
        }
    }

    /// <summary>
    /// Action callback that can be passed to PipelineRunner.
    /// </summary>
    public Action<string, string> AsCallback() => Write;

    /// <summary>
    /// Flush any remaining buffered output and wait for all pending flushes to complete.
    /// After calling this method, no new writes will be accepted.
    /// </summary>
    public async Task FlushAsync()
    {
        Chunk? last;
        List<Task> pending;
        lock (_lock)
        {
            _draining = true;
            last = _buffer.Length > 0 ? TakeLocked() : null;
            pending = new List<Task>(_pendingFlushes);
            _pendingFlushes.Clear();
        }

        // An armed flush has nothing left to send; this releases it now rather than at the end of its wait
        _drained.Cancel();

        if (last is { } chunk)
        {
            await SendChunkAsync(chunk);
        }

        await Task.WhenAll(pending);
    }

    private async Task FlushLaterAsync(TimeSpan delay)
    {
        await Task.Delay(delay, _drained.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Chunk? due = null;
        lock (_lock)
        {
            _flushArmed = false;
            // Draining means FlushAsync sends what's left; an empty buffer means a write already flushed it
            if (!_draining && _buffer.Length > 0)
            {
                due = TakeLocked();
            }
        }

        if (due is { } chunk)
        {
            await SendChunkAsync(chunk);
        }
    }

    // Taking the whole buffer keeps every chunk a whole number of NDJSON lines; don't trim it to a byte budget, since readers parse chunks independently and a split line is unrecoverable.
    private Chunk TakeLocked()
    {
        var chunk = new Chunk(++_sequenceNumber, _buffer.ToString());
        _buffer.Clear();
        _lastFlush = DateTime.UtcNow;
        return chunk;
    }

    private TaskCompletionSource RegisterLocked()
    {
        // A failed one stays, for FlushAsync to surface
        _pendingFlushes.RemoveAll(t => t.IsCompletedSuccessfully);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFlushes.Add(sent.Task);
        return sent;
    }

    /// <summary>Settles a registered send as <paramref name="work"/> ends, carrying its failure to whoever awaits it (FlushAsync).</summary>
    private static async Task CompleteAsync(TaskCompletionSource sent, Task work)
    {
        try
        {
            await work;
            sent.SetResult();
        }
        catch (Exception ex)
        {
            sent.SetException(ex);
        }
    }

    private async Task SendChunkAsync(Chunk chunk)
    {
        await _sender.SendOrBufferAsync(nameof(IWorkerHub.StreamLogs), new LogChunk
        {
            JobId = _jobId,
            AssignmentId = _assignmentId,
            SequenceNumber = chunk.Sequence,
            Content = chunk.Content,
            Timestamp = DateTime.UtcNow
        });
    }
}
