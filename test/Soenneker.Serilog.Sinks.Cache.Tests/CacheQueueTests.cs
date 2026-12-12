using System;
using System.Threading.Tasks;
using Serilog;

namespace Soenneker.Serilog.Sinks.Cache.Tests;

public sealed class CacheQueueTests : IFormatProvider
{
    public object? GetFormat(Type? formatType) => throw new FormatException("Formatter failure");

    [Test]
    public async Task FormattingFailureDoesNotStrandCommands()
    {
        await using var sink = new SerilogCacheSink(1, outputTemplate: "{Timestamp:O}", formatProvider: this);
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        logger.Information("bad");
        var snapshot = await sink.Snapshot().WaitAsync(TimeSpan.FromSeconds(5));
        if (snapshot.Count != 0)
            throw new InvalidOperationException("A failed event was retained.");
        await sink.Clear().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task BoundedQueuePreservesRecentEventsAndCommands()
    {
        await using var sink = new SerilogCacheSink(2, outputTemplate: "{Message:lj}");
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        for (int i = 0; i < 1000; i++)
            logger.Information("event {Number}", i);

        await sink.Disable();
        logger.Information("ignored");
        var actual = await sink.Drain();
        if (actual is not ["event 998", "event 999"] || (await sink.Snapshot()).Count != 0)
            throw new InvalidOperationException("Unexpected drain order or retained events.");
    }
}
