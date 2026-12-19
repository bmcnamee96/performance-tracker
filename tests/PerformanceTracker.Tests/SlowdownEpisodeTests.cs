using System.Text.Json;
using Microsoft.Data.Sqlite;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Interfaces;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Core.Services;
using PerformanceTracker.Infrastructure.Logging;
using PerformanceTracker.Infrastructure.Services;
using PerformanceTracker.Infrastructure.Storage;
using Xunit;

namespace PerformanceTracker.Tests;

/// <summary>Covers one saved row and one start/end export pair per slowdown, including duplicates and shutdown.</summary>
public sealed class SlowdownEpisodeTests
{
    private const string MaxedOut = "Processor maxed out";
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 15, 52, 20, TimeSpan.Zero);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    private static PerformanceEvent Detection(double startSecond, double endSecond, string summary = MaxedOut,
        EventSeverity severity = EventSeverity.Warning) => new()
        {
            StartedAtUtc = Start.AddSeconds(startSecond),
            EndedAtUtc = Start.AddSeconds(endSecond),
            Summary = summary,
            LikelyCause = "Something was using a lot of processing power.",
            Severity = severity,
            TriggerSample = new MetricSample { TimestampUtc = Start.AddSeconds(endSecond), CpuUsagePercent = 100, MemoryUsedPercent = 50 }
        };

    [Fact]
    public void SameKindExtendsTheOpenEpisodeAcrossAGapAndEscalates()
    {
        PerformanceEvent? extended = EventMerging.TryExtendOpen(
            Detection(0, 10),
            Detection(25, 25, severity: EventSeverity.Critical));

        Assert.NotNull(extended);
        Assert.Equal(Start, extended.StartedAtUtc);
        Assert.Equal(Start.AddSeconds(25), extended.EndedAtUtc);
        Assert.Equal(EventSeverity.Critical, extended.Severity);
    }

    [Fact]
    public void OtherKindAfterAGapIsANewEpisode()
    {
        Assert.Null(EventMerging.TryExtendOpen(Detection(0, 10), Detection(25, 25, summary: "Disk very busy")));
    }

    [Fact]
    public void CombiningAnEarlierReportKeepsTheLaterEndAndTrigger()
    {
        PerformanceEvent combined = EventMerging.Combine(Detection(4, 20), Detection(0, 15, severity: EventSeverity.Critical));

        Assert.Equal(Start, combined.StartedAtUtc);
        Assert.Equal(Start.AddSeconds(20), combined.EndedAtUtc);
        Assert.Equal(Start.AddSeconds(20), combined.TriggerSample.TimestampUtc);
        Assert.Equal(EventSeverity.Critical, combined.Severity);
    }

    [Fact]
    public async Task RepositoryJoinsSameKindSavedSecondsAgoInsteadOfInsertingDuplicates()
    {
        using TestDatabase database = await TestDatabase.CreateAsync();
        SqliteSampleRepository repository = database.Repository;

        // The 15:52 spike seen by three copies of the app, about a second apart.
        SavedPerformanceEvent first = await repository.SaveOrExtendPerformanceEventAsync(Detection(3.98, 3.98), EventMerging.DuplicateWindow, CancellationToken.None);
        SavedPerformanceEvent second = await repository.SaveOrExtendPerformanceEventAsync(Detection(5.15, 5.15), EventMerging.DuplicateWindow, CancellationToken.None);
        SavedPerformanceEvent third = await repository.SaveOrExtendPerformanceEventAsync(
            Detection(5.49, 5.49, severity: EventSeverity.Critical), EventMerging.DuplicateWindow, CancellationToken.None);

        Assert.True(first.IsNew);
        Assert.False(second.IsNew);
        Assert.False(third.IsNew);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Id, third.Id);
        PerformanceEvent saved = Assert.Single(repository.ReadPerformanceEvents(Start.AddHours(-1)));
        Assert.Equal(Start.AddSeconds(3.98), saved.StartedAtUtc);
        Assert.Equal(Start.AddSeconds(5.49), saved.EndedAtUtc);
        Assert.Equal(EventSeverity.Critical, saved.Severity);
    }

    [Fact]
    public async Task RepositoryKeepsOtherKindsAndLaterSlowdownsSeparate()
    {
        using TestDatabase database = await TestDatabase.CreateAsync();
        SqliteSampleRepository repository = database.Repository;

        SavedPerformanceEvent first = await repository.SaveOrExtendPerformanceEventAsync(Detection(0, 10), EventMerging.DuplicateWindow, CancellationToken.None);
        SavedPerformanceEvent otherKind = await repository.SaveOrExtendPerformanceEventAsync(
            Detection(11, 11, summary: "Disk very busy"), EventMerging.DuplicateWindow, CancellationToken.None);
        SavedPerformanceEvent later = await repository.SaveOrExtendPerformanceEventAsync(Detection(60, 60), EventMerging.DuplicateWindow, CancellationToken.None);

        Assert.True(otherKind.IsNew);
        Assert.True(later.IsNew);
        Assert.Equal(3, new HashSet<long> { first.Id, otherKind.Id, later.Id }.Count);
        Assert.Equal(3, repository.ReadPerformanceEvents(Start.AddHours(-1)).Count);
    }

    [Fact]
    public async Task OneRowAndOneStartEndPairWhileTheSlowdownContinues()
    {
        using TestDatabase database = await TestDatabase.CreateAsync();
        using AgentLogWriter log = database.CreateLogWriter();
        using SlowdownEpisodeRecorder recorder = new(database.Repository, log, Cooldown);

        await recorder.RecordAsync(Detection(0, 0), CancellationToken.None);
        await recorder.CloseIfExpiredAsync(Start.AddSeconds(5), CancellationToken.None);
        await recorder.RecordAsync(Detection(0, 5), CancellationToken.None);
        // A quiet stretch shorter than the cooldown, then the same kind again, worse: still the same episode.
        await recorder.CloseIfExpiredAsync(Start.AddSeconds(25), CancellationToken.None);
        await recorder.RecordAsync(Detection(25, 25, severity: EventSeverity.Critical), CancellationToken.None);
        await recorder.CloseIfExpiredAsync(Start.AddSeconds(56), CancellationToken.None);
        Assert.Null(recorder.OpenEpisode);

        PerformanceEvent saved = Assert.Single(database.Repository.ReadPerformanceEvents(Start.AddHours(-1)));
        Assert.Equal(Start, saved.StartedAtUtc);
        Assert.Equal(Start.AddSeconds(25), saved.EndedAtUtc);
        Assert.Equal(EventSeverity.Critical, saved.Severity);

        List<JsonElement> slowdowns = await ReadSlowdownsAsync(log);
        Assert.Equal(["start", "end"], slowdowns.Select(row => row.GetProperty("phase").GetString()));
        Assert.Single(slowdowns.Select(row => row.GetProperty("eventId").GetInt64()).Distinct());
        JsonElement end = slowdowns[1];
        Assert.Equal("Critical", end.GetProperty("severity").GetString());
        Assert.Equal(25, end.GetProperty("durationSeconds").GetDouble(), 3);
    }

    [Fact]
    public async Task JoiningAnotherWritersRowWritesNoSecondStart()
    {
        using TestDatabase database = await TestDatabase.CreateAsync();
        long otherId = await database.Repository.SavePerformanceEventAsync(Detection(3.98, 3.98), CancellationToken.None);
        using AgentLogWriter log = database.CreateLogWriter();
        using SlowdownEpisodeRecorder recorder = new(database.Repository, log, Cooldown);

        await recorder.RecordAsync(Detection(5.15, 5.15), CancellationToken.None);
        await recorder.RecordAsync(Detection(5.15, 10.15), CancellationToken.None);
        Assert.Equal(otherId, recorder.OpenEpisodeId);
        await recorder.StopAsync(CancellationToken.None);

        PerformanceEvent saved = Assert.Single(database.Repository.ReadPerformanceEvents(Start.AddHours(-1)));
        Assert.Equal(Start.AddSeconds(3.98), saved.StartedAtUtc);
        Assert.Equal(Start.AddSeconds(10.15), saved.EndedAtUtc);
        JsonElement end = Assert.Single(await ReadSlowdownsAsync(log));
        Assert.Equal("end", end.GetProperty("phase").GetString());
        Assert.Equal(otherId, end.GetProperty("eventId").GetInt64());
    }

    [Fact]
    public async Task ShutdownClosesTheOpenEpisodeOnceAndIgnoresLaterDetections()
    {
        using TestDatabase database = await TestDatabase.CreateAsync();
        using AgentLogWriter log = database.CreateLogWriter();
        using SlowdownEpisodeRecorder recorder = new(database.Repository, log, Cooldown);

        await recorder.RecordAsync(Detection(0, 0, summary: "Big upload while PC was busy"), CancellationToken.None);
        await recorder.RecordAsync(Detection(0, 20, summary: "Big upload while PC was busy"), CancellationToken.None);

        using CancellationTokenSource spent = new();
        await spent.CancelAsync();
        // The host may already be out of shutdown budget; the end record is still queued.
        await recorder.StopAsync(spent.Token);
        await recorder.StopAsync(CancellationToken.None);
        await recorder.RecordAsync(Detection(21, 21, summary: "Big upload while PC was busy"), CancellationToken.None);

        Assert.Null(recorder.OpenEpisode);
        PerformanceEvent saved = Assert.Single(database.Repository.ReadPerformanceEvents(Start.AddHours(-1)));
        Assert.Equal(Start.AddSeconds(20), saved.EndedAtUtc);
        List<JsonElement> slowdowns = await ReadSlowdownsAsync(log);
        Assert.Equal(["start", "end"], slowdowns.Select(row => row.GetProperty("phase").GetString()));
        Assert.Equal(Start.AddSeconds(20).UtcDateTime, slowdowns[1].GetProperty("endedAtUtc").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public async Task ShutdownSavesFinalBoundsWhenTheLastUpdateFailed()
    {
        using TestDatabase database = await TestDatabase.CreateAsync();
        FlakyRepository repository = new(database.Repository);
        using AgentLogWriter log = database.CreateLogWriter();
        using SlowdownEpisodeRecorder recorder = new(repository, log, Cooldown);

        await recorder.RecordAsync(Detection(0, 0), CancellationToken.None);
        repository.FailNextUpdate = true;
        await Assert.ThrowsAsync<SqliteException>(() => recorder.RecordAsync(Detection(0, 15), CancellationToken.None));
        Assert.Equal(Start, Assert.Single(database.Repository.ReadPerformanceEvents(Start.AddHours(-1))).EndedAtUtc);

        await recorder.StopAsync(CancellationToken.None);

        Assert.Equal(Start.AddSeconds(15), Assert.Single(database.Repository.ReadPerformanceEvents(Start.AddHours(-1))).EndedAtUtc);
        List<JsonElement> slowdowns = await ReadSlowdownsAsync(log);
        Assert.Equal(15, slowdowns[^1].GetProperty("durationSeconds").GetDouble(), 3);
    }

    private static async Task<List<JsonElement>> ReadSlowdownsAsync(AgentLogWriter log)
    {
        await log.CompleteAsync(CancellationToken.None);
        List<JsonElement> rows = [];
        foreach (string path in Directory.EnumerateFiles(log.DirectoryPath, "*.jsonl").Order())
        {
            foreach (string line in await File.ReadAllLinesAsync(path, CancellationToken.None))
            {
                using JsonDocument document = JsonDocument.Parse(line);
                if (document.RootElement.GetProperty("type").GetString() == "slowdown")
                {
                    rows.Add(document.RootElement.Clone());
                }
            }
        }

        return rows;
    }

    private sealed class FlakyRepository(SqliteSampleRepository inner) : ISampleRepository
    {
        public bool FailNextUpdate { get; set; }

        public Task EnsureCreatedAsync(CancellationToken cancellationToken) => inner.EnsureCreatedAsync(cancellationToken);

        public Task SaveMetricSampleAsync(MetricSample sample, CancellationToken cancellationToken) =>
            inner.SaveMetricSampleAsync(sample, cancellationToken);

        public Task<long> SavePerformanceEventAsync(PerformanceEvent performanceEvent, CancellationToken cancellationToken) =>
            inner.SavePerformanceEventAsync(performanceEvent, cancellationToken);

        public Task UpdatePerformanceEventAsync(long id, PerformanceEvent performanceEvent, CancellationToken cancellationToken)
        {
            if (FailNextUpdate)
            {
                FailNextUpdate = false;
                throw new SqliteException("database is locked", 5);
            }

            return inner.UpdatePerformanceEventAsync(id, performanceEvent, cancellationToken);
        }
    }

    private sealed class TestDatabase : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("slowdown-episode-tests-").FullName;

        private TestDatabase() => Repository = new SqliteSampleRepository(Path.Combine(_folder, "tracker.db"));

        public SqliteSampleRepository Repository { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            TestDatabase database = new();
            await database.Repository.EnsureCreatedAsync(CancellationToken.None);
            return database;
        }

        public AgentLogWriter CreateLogWriter() =>
            new(Repository.DatabasePath, new AgentLogSettings { IncludeMinuteRollups = false }, new RetentionSettings());

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_folder, recursive: true);
        }
    }
}
