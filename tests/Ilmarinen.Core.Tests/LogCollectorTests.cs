using Ilmarinen.Worker.Services;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using System.Collections.Generic;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class LogCollectorTests
{
    private MessageBuffer _messageBuffer = null!;
    private LoggerCapture _logger = null!;
    private LogCollector _collector = null!;

    [SetUp]
    public void SetUp()
    {
        // No connection, so every chunk lands in the inspectable MessageBuffer instead of going over the wire.
        _messageBuffer = new MessageBuffer();
        _logger = new LoggerCapture();
        _collector = new LogCollector(Guid.NewGuid(), Guid.NewGuid(), new BufferedHubSender(() => null, _messageBuffer, _logger), _logger);
    }

    [Test]
    public async Task WritesBeforeFlush_AreDeliveredAsChunks()
    {
        _collector.Write("o", "hello stdout\n");
        _collector.Write("e", "hello stderr\n");
        await _collector.FlushAsync();

        var entries = LogChunkDrain.DrainEntries(_messageBuffer);

        Assert.That(entries, Does.Contain(("o", "hello stdout\n")));
        Assert.That(entries, Does.Contain(("e", "hello stderr\n")));
    }

    /// <summary>A line written just before a hang must still reach the server: nothing else may ever come along to push it out.</summary>
    [Test]
    public async Task Write_WithNothingAfter_IsSentWithoutAFlush()
    {
        _collector.Write("m", "last words\n");

        var entries = new List<(string Type, string Data)>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (entries.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            entries.AddRange(LogChunkDrain.DrainEntries(_messageBuffer));
        }

        Assert.That(entries, Is.EqualTo(new[] { ("m", "last words\n") }));
    }

    /// <summary>The job's outcome is reported right after the final flush, so no chunk may follow it.</summary>
    [Test]
    public async Task FlushAsync_NothingSentAfterwards()
    {
        _collector.Write("o", "one\n");
        _collector.Write("o", "two\n");
        await _collector.FlushAsync();
        var flushed = LogChunkDrain.DrainEntries(_messageBuffer);

        await Task.Delay(500);

        Assert.That(flushed, Is.EqualTo(new[] { ("o", "one\n"), ("o", "two\n") }));
        Assert.That(LogChunkDrain.DrainEntries(_messageBuffer), Is.Empty);
    }

    [Test]
    public async Task WriteAfterFlush_IsDroppedWithWarning()
    {
        _collector.Write("o", "before flush\n");
        await _collector.FlushAsync();
        LogChunkDrain.DrainEntries(_messageBuffer);

        _collector.Write("o", "after flush\n");

        Assert.That(LogChunkDrain.DrainEntries(_messageBuffer), Is.Empty);
        Assert.That(_logger.Entries, Has.Some.Matches<LoggerCapture.Entry>(e => e.Level == LogLevel.Warning && e.Message.Contains("after flush")));
    }
}
