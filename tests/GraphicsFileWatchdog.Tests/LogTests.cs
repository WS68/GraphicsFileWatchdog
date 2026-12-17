using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class LogTests
{
    [Fact]
    public void Clear_RemovesRetainedLinesAndAllowsSubsequentBoundedWrites()
    {
        var log = new TimestampedLog(new FixedClock(new DateTimeOffset(2026, 12, 12, 9, 8, 7, TimeSpan.Zero)));
        log.Clear();
        log.Write("before\nclear");
        log.Clear();
        log.Clear();
        Assert.Empty(log.Lines);

        for (var index = 0; index <= TimestampedLog.MaximumLines; index++)
            log.Write($"after-{index}");

        Assert.Equal(TimestampedLog.MaximumLines, log.Lines.Count);
        Assert.Equal("[09:08:07] after-1", log.Lines[0]);
        Assert.Equal("[09:08:07] after-1000", log.Lines[^1]);
    }

    [Fact]
    public void Write_FormatsTimestampAndRetainsOnlyNewestThousandLines()
    {
        var log = new TimestampedLog(new FixedClock(new DateTimeOffset(2026, 12, 12, 9, 8, 7, TimeSpan.Zero)));

        for (var index = 0; index <= TimestampedLog.MaximumLines; index++)
        {
            log.Write($"entry-{index}");
        }

        Assert.Equal(TimestampedLog.MaximumLines, log.Lines.Count);
        Assert.Equal("[09:08:07] entry-1", log.Lines[0]);
        Assert.Equal("[09:08:07] entry-1000", log.Lines[^1]);
    }

    [Fact]
    public void Write_NormalizesMultilineMessagesAndTimestampsEveryVisibleLine()
    {
        var log = new TimestampedLog(new FixedClock(new DateTimeOffset(2026, 12, 12, 9, 8, 7, TimeSpan.Zero)));

        log.Write("first\r\n\rsecond\n");

        Assert.Equal(
            new[] { "[09:08:07] first", "[09:08:07] ", "[09:08:07] second", "[09:08:07] " },
            log.Lines);
    }

    [Fact]
    public void Write_TrimsMultilineMessageByOldestLineWithoutLosingLaterUpdates()
    {
        var log = new TimestampedLog(new FixedClock(new DateTimeOffset(2026, 12, 12, 9, 8, 7, TimeSpan.Zero)));
        for (var index = 0; index < TimestampedLog.MaximumLines - 1; index++)
        {
            log.Write($"entry-{index}");
        }

        var delivered = new List<string>();
        log.Changed += delivered.Add;
        log.Write("multi-a\nmulti-b\nmulti-c");
        log.Write("after-trim");

        Assert.Equal(TimestampedLog.MaximumLines, log.Lines.Count);
        Assert.Equal("[09:08:07] entry-3", log.Lines[0]);
        Assert.Equal("[09:08:07] after-trim", log.Lines[^1]);
        Assert.Equal(new[] { "[09:08:07] multi-a", "[09:08:07] multi-b", "[09:08:07] multi-c", "[09:08:07] after-trim" }, delivered);
    }

    [Fact]
    public async Task Write_FromManyBackgroundProducersKeepsBoundedTimestampedLines()
    {
        var log = new TimestampedLog(new FixedClock(new DateTimeOffset(2026, 12, 12, 9, 8, 7, TimeSpan.Zero)));
        var delivered = new System.Collections.Concurrent.ConcurrentBag<string>();
        log.Changed += delivered.Add;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(producer => Task.Run(() =>
        {
            for (var entry = 0; entry < 250; entry++)
                log.Write($"producer-{producer}-entry-{entry}");
        })));

        Assert.Equal(TimestampedLog.MaximumLines, log.Lines.Count);
        Assert.Equal(2_000, delivered.Count);
        Assert.All(log.Lines, line => Assert.StartsWith("[09:08:07] producer-", line));
        Assert.Equal(log.Lines.Distinct().Count(), log.Lines.Count);
    }

    [Fact]
    public void Write_LongMultilineDiagnosticIsSplitBeforeOldestLineEviction()
    {
        var log = new TimestampedLog(new FixedClock(new DateTimeOffset(2026, 12, 12, 9, 8, 7, TimeSpan.Zero)));
        var diagnostic = string.Join('\n', Enumerable.Range(0, TimestampedLog.MaximumLines + 25)
            .Select(index => $"diagnostic-{index:D4}-" + new string('x', 256)));

        log.Write(diagnostic);

        Assert.Equal(TimestampedLog.MaximumLines, log.Lines.Count);
        Assert.StartsWith("[09:08:07] diagnostic-0025-", log.Lines[0]);
        Assert.StartsWith("[09:08:07] diagnostic-1024-", log.Lines[^1]);
        Assert.All(log.Lines, line => Assert.StartsWith("[09:08:07] ", line));
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now { get; } = now;
    }
}
