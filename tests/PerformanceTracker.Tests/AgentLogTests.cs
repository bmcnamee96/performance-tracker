using System.Text.Json;
using Microsoft.Extensions.Logging;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Infrastructure.Logging;
using Xunit;

namespace PerformanceTracker.Tests;

public sealed class AgentLogTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 34, 0, DateTimeKind.Utc);

    [Fact]
    public void MinuteRollupUsesAvailableReadingsAndClosesOnClockBoundary()
    {
        MinuteRollup rollup = new();
        Assert.Null(rollup.Add(new MetricSample
        {
            TimestampUtc = Now.AddSeconds(5),
            CpuUsagePercent = 20,
            MemoryUsedPercent = 60,
            AvailableMemoryMb = 5000,
            DiskQueueLength = 4,
            NetworkSendKbps = 0,
            TopProcessName = "old"
        }, "editor"));
        Assert.Null(rollup.Add(new MetricSample
        {
            TimestampUtc = Now.AddSeconds(10),
            MemoryUsedPercent = 90,
            AvailableMemoryMb = 1000,
            NetworkSendKbps = 100
        }, "browser"));
        Assert.Null(rollup.Add(new MetricSample
        {
            TimestampUtc = Now.AddSeconds(15),
            CpuUsagePercent = 80,
            MemoryUsedPercent = 75,
            AvailableMemoryMb = 2000,
            DiskQueueLength = 2,
            TopProcessName = "browser",
            TopProcessMemoryMb = 250
        }, "Browser"));

        MinuteLogRecord? minute = rollup.Add(new MetricSample { TimestampUtc = Now.AddMinutes(2) }, null);

        Assert.NotNull(minute);
        Assert.Equal(Now, minute.MinuteStartedAtUtc);
        Assert.Equal(3, minute.SampleCount);
        Assert.Equal(new MinuteMetric(50, 80), minute.CpuUsagePercent);
        Assert.Equal(new MinuteMetric(75, 90), minute.MemoryUsedPercent);
        Assert.Equal(new MinuteMetric(3, 4), minute.DiskQueueLength);
        Assert.Equal(new MinuteMetric(50, 100), minute.NetworkSendKbps);
        Assert.Null(minute.GpuUsagePercent);
        Assert.Equal(1000, minute.MinAvailableMemoryMb);
        Assert.Equal("browser", minute.ForegroundApp);
        Assert.Equal("browser", minute.TopProcessName);
        Assert.Equal(250, minute.TopProcessMemoryMb);

        MinuteLogRecord? partial = rollup.Flush();
        Assert.NotNull(partial);
        Assert.Equal(Now.AddMinutes(2), partial.MinuteStartedAtUtc);
        Assert.Equal(1, partial.SampleCount);
        Assert.Null(rollup.Flush());
    }

    [Fact]
    public async Task WritesCamelCaseJsonLinesAndIncludesOnlyAvailableFields()
    {
        using TestFolder folder = new();
        using AgentLogWriter writer = folder.CreateWriter();
        using AgentLoggerProvider provider = new(writer);
        ILogger logger = provider.CreateLogger("PerformanceTracker.Tests.Example");

        writer.Write(new SessionLogRecord("start")
        {
            Ts = Now,
            AppVersion = "1.2.3",
            OsVersion = "Windows",
            LogicalCpuCount = 12,
            TotalRamMb = 32768,
            SampleIntervalSeconds = 5,
            Collector = new CollectorSettings(),
            Retention = AgentLogRetention.FromSettings(new RetentionSettings(), new AgentLogSettings()),
            IncludeMinuteRollups = true
        });
        writer.Write(new MinuteLogRecord(Now, 12)
        {
            Ts = Now,
            CpuUsagePercent = new MinuteMetric(30, 55),
            MinAvailableMemoryMb = 7120
        });

        MetricSample sample = new()
        {
            TimestampUtc = Now,
            MemoryUsedPercent = 95,
            AvailableMemoryMb = 420,
            CpuFrequencyMHz = 2600,
            Uptime = TimeSpan.FromHours(1),
            Processes = [new RunningProcessInfo { Id = 5, Name = "example" }]
        };
        PerformanceEvent episode = new()
        {
            StartedAtUtc = Now.AddSeconds(-10),
            EndedAtUtc = Now,
            Severity = EventSeverity.Warning,
            Summary = "Memory full",
            LikelyCause = "Biggest app: browser",
            TriggerSample = sample
        };
        writer.Write(SlowdownLogRecord.FromEpisode("start", 7, episode) with { Ts = Now });
        writer.Write(SlowdownLogRecord.FromEpisode("end", 7, episode) with { Ts = Now });
        Assert.False(logger.IsEnabled(LogLevel.Debug));
        logger.Log(LogLevel.Debug, new EventId(1000), "Captured", null, static (message, _) => message);
        // Use a thrown exception so the serialized stack is present.
        Exception exception = Record.Exception(ThrowTestException);
        logger.Log(LogLevel.Warning, new EventId(1001), "Reading failed\nWill retry", exception, static (message, _) => message);
        writer.Write(new SessionLogRecord("stop") { Ts = Now });

        await writer.CompleteAsync(CancellationToken.None);

        string file = Path.Combine(writer.DirectoryPath, "perf-2026-12-19.jsonl");
        byte[] bytes = await File.ReadAllBytesAsync(file, CancellationToken.None);
        Assert.Equal((byte)'{', bytes[0]);
        List<JsonElement> rows = [];
        foreach (string path in Directory.EnumerateFiles(writer.DirectoryPath, "*.jsonl").Order())
        {
            foreach (string line in await File.ReadAllLinesAsync(path, CancellationToken.None))
            {
                using JsonDocument document = JsonDocument.Parse(line);
                rows.Add(document.RootElement.Clone());
            }
        }

        Assert.Equal(6, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(1, row.GetProperty("schema").GetInt32());
            Assert.EndsWith("Z", row.GetProperty("ts").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(row.EnumerateObject(), property => property.Value.ValueKind == JsonValueKind.Null);
        });

        JsonElement start = Assert.Single(rows, row => row.GetProperty("type").GetString() == "session" && row.GetProperty("event").GetString() == "start");
        Assert.Equal("1.2.3", start.GetProperty("appVersion").GetString());
        Assert.Equal("Windows", start.GetProperty("osVersion").GetString());
        Assert.Equal(12, start.GetProperty("logicalCpuCount").GetInt32());
        Assert.Equal(32768, start.GetProperty("totalRamMb").GetInt32());
        Assert.Equal(5, start.GetProperty("sampleIntervalSeconds").GetInt32());
        Assert.Equal(90, start.GetProperty("collector").GetProperty("cpuHighPercent").GetDouble());
        Assert.Equal(30, start.GetProperty("retention").GetProperty("agentLogRetentionDays").GetInt32());
        Assert.True(start.GetProperty("includeMinuteRollups").GetBoolean());
        JsonElement stop = Assert.Single(rows, row => row.GetProperty("type").GetString() == "session" && row.GetProperty("event").GetString() == "stop");
        Assert.Equal(4, stop.EnumerateObject().Count());

        JsonElement minute = Assert.Single(rows, row => row.GetProperty("type").GetString() == "minute");
        Assert.Equal(Now, minute.GetProperty("minuteStartedAtUtc").GetDateTime());
        Assert.Equal(12, minute.GetProperty("sampleCount").GetInt32());
        Assert.Equal(30, minute.GetProperty("cpuUsagePercent").GetProperty("avg").GetDouble());
        Assert.Equal(55, minute.GetProperty("cpuUsagePercent").GetProperty("max").GetDouble());
        Assert.Equal(7120, minute.GetProperty("minAvailableMemoryMb").GetInt32());
        Assert.False(minute.TryGetProperty("gpuUsagePercent", out _));
        Assert.False(minute.TryGetProperty("foregroundApp", out _));

        var slowdowns = rows.Where(row => row.GetProperty("type").GetString() == "slowdown").ToArray();
        Assert.Collection(slowdowns,
            row => Assert.Equal("start", row.GetProperty("phase").GetString()),
            row => Assert.Equal("end", row.GetProperty("phase").GetString()));
        Assert.All(slowdowns, row =>
        {
            Assert.Equal(7, row.GetProperty("eventId").GetInt64());
            Assert.Equal("Warning", row.GetProperty("severity").GetString());
            Assert.Equal("Memory full", row.GetProperty("summary").GetString());
            Assert.Equal("Biggest app: browser", row.GetProperty("likelyCause").GetString());
            Assert.Equal(Now.AddSeconds(-10), row.GetProperty("startedAtUtc").GetDateTime());
            Assert.Equal(Now, row.GetProperty("endedAtUtc").GetDateTime());
            Assert.Equal(10, row.GetProperty("durationSeconds").GetDouble());
            Assert.False(row.TryGetProperty("foregroundApp", out _));
            JsonElement trigger = row.GetProperty("triggerSample");
            Assert.Equal(2600, trigger.GetProperty("cpuFrequencyMHz").GetDouble());
            Assert.Equal("01:00:00", trigger.GetProperty("uptime").GetString());
            Assert.False(trigger.TryGetProperty("gpuUsagePercent", out _));
            Assert.False(trigger.TryGetProperty("processes", out _));
        });

        JsonElement log = Assert.Single(rows, row => row.GetProperty("type").GetString() == "log");
        Assert.Equal("PerformanceTracker.Tests.Example", log.GetProperty("category").GetString());
        Assert.Equal("Warning", log.GetProperty("level").GetString());
        Assert.Equal(1001, log.GetProperty("eventId").GetInt32());
        Assert.Equal("Reading failed\nWill retry", log.GetProperty("message").GetString());
        JsonElement details = log.GetProperty("exception");
        Assert.Equal("System.InvalidOperationException", details.GetProperty("type").GetString());
        Assert.Equal("Example failure", details.GetProperty("message").GetString());
        Assert.Contains(nameof(ThrowTestException), details.GetProperty("stack").GetString(), StringComparison.Ordinal);
        string readme = await File.ReadAllTextAsync(Path.Combine(writer.DirectoryPath, "README.md"), CancellationToken.None);
        Assert.Contains(folder.DatabasePath, readme, StringComparison.Ordinal);
        Assert.Contains("| 30 days |", readme, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppendsAndRollsAtLocalMidnight()
    {
        using TestFolder folder = new();
        DateTime midnight = new(2026, 12, 20, 5, 0, 0, DateTimeKind.Utc);

        using (AgentLogWriter firstSession = folder.CreateWriter())
        {
            firstSession.Write(new SessionLogRecord("start") { Ts = midnight.AddSeconds(-10) });
            await firstSession.CompleteAsync(CancellationToken.None);
        }

        using AgentLogWriter writer = folder.CreateWriter();
        writer.Write(new SessionLogRecord("start") { Ts = midnight.AddSeconds(-1) });
        writer.Write(new SessionLogRecord("stop") { Ts = midnight });
        await writer.CompleteAsync(CancellationToken.None);

        Assert.Equal(2, (await File.ReadAllLinesAsync(Path.Combine(writer.DirectoryPath, "perf-2026-12-19.jsonl"), CancellationToken.None)).Length);
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(writer.DirectoryPath, "perf-2026-12-20.jsonl"), CancellationToken.None));
    }

    [Fact]
    public async Task RetentionPrunesOnlyExpiredDailyFilesOnStartupAndOnTheNextDay()
    {
        using TestFolder folder = new();
        Directory.CreateDirectory(folder.LogsPath);
        string expired = Path.Combine(folder.LogsPath, "perf-2026-12-16.jsonl");
        string cutoff = Path.Combine(folder.LogsPath, "perf-2026-12-17.jsonl");
        string malformed = Path.Combine(folder.LogsPath, "perf-not-a-date.jsonl");
        string unrelated = Path.Combine(folder.LogsPath, "archive.jsonl");
        foreach (string path in new[] { expired, cutoff, malformed, unrelated })
        {
            await File.WriteAllTextAsync(path, "example", CancellationToken.None);
        }

        TestClock clock = new();
        using AgentLogWriter writer = folder.CreateWriter(new AgentLogSettings { RetentionDays = 2 }, clock);
        writer.Write(new SessionLogRecord("start") { Ts = Now });
        await WaitForLogFileAsync(Path.Combine(folder.LogsPath, "perf-2026-12-19.jsonl"));
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(cutoff));

        clock.AdvanceOneDay();
        writer.Write(new SessionLogRecord("stop") { Ts = Now.AddDays(1) });
        await writer.CompleteAsync(CancellationToken.None);

        Assert.False(File.Exists(cutoff));
        Assert.True(File.Exists(malformed));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task UnwritableLogDirectoryDoesNotFailTheProducerOrShutdown()
    {
        using TestFolder folder = new();
        await File.WriteAllTextAsync(folder.LogsPath, "A file occupies the directory path.", CancellationToken.None);
        using AgentLogWriter writer = folder.CreateWriter();
        writer.Write(new SessionLogRecord("start") { Ts = Now });
        await writer.CompleteAsync(CancellationToken.None);
        Assert.True(File.Exists(folder.LogsPath));
    }

    [Fact]
    public async Task DisabledWriterDoesNotCreateTheExport()
    {
        using TestFolder folder = new();
        using AgentLogWriter writer = folder.CreateWriter(new AgentLogSettings { Enabled = false });
        Assert.False(writer.IncludeMinuteRollups);
        writer.Write(new SessionLogRecord("start") { Ts = Now });
        await writer.CompleteAsync(CancellationToken.None);
        Assert.False(Directory.Exists(folder.LogsPath));
    }

    private static void ThrowTestException() => throw new InvalidOperationException("Example failure");

    private static async Task WaitForLogFileAsync(string path)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!File.Exists(path))
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class TestFolder : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("agent-log-tests-").FullName;

        public string DatabasePath => Path.Combine(_path, "tracker.db");

        public string LogsPath => Path.Combine(_path, "logs");

        public AgentLogWriter CreateWriter(AgentLogSettings? settings = null, TestClock? clock = null) =>
            new(DatabasePath, settings ?? new AgentLogSettings(), new RetentionSettings(), clock ?? new TestClock());

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks = Now.Ticks;

        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("Test UTC-5", TimeSpan.FromHours(-5), "Test UTC-5", "Test UTC-5");

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void AdvanceOneDay() => Interlocked.Add(ref _ticks, TimeSpan.TicksPerDay);
    }
}
