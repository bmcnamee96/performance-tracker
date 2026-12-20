using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Infrastructure.Logging;

public abstract record AgentLogRecord(string Type)
{
    public DateTime Ts { get; init; } = DateTime.UtcNow;

    public int Schema { get; } = 1;
}

public sealed record SessionLogRecord(string Event) : AgentLogRecord("session")
{
    public string? AppVersion { get; init; }

    public string? OsVersion { get; init; }

    public int? LogicalCpuCount { get; init; }

    public long? TotalRamMb { get; init; }

    public int? SampleIntervalSeconds { get; init; }

    public CollectorSettings? Collector { get; init; }

    public AgentLogRetention? Retention { get; init; }

    public bool? IncludeMinuteRollups { get; init; }
}

public sealed record AgentLogRetention(
    int RawSampleRetentionHours,
    int EventRetentionDays,
    int AppMemoryRetentionDays,
    int DailySummaryRetentionDays,
    int AgentLogRetentionDays,
    int DriveSpaceRetentionDays)
{
    public static AgentLogRetention FromSettings(RetentionSettings retention, AgentLogSettings agentLog) => new(
        Math.Max(1, retention.RawSampleRetentionHours),
        Math.Max(1, retention.EventRetentionDays),
        Math.Max(1, retention.AppMemoryRetentionDays),
        Math.Max(1, retention.DailySummaryRetentionDays),
        Math.Max(1, agentLog.RetentionDays),
        Math.Max(1, retention.DriveSpaceRetentionDays));
}

public sealed record SlowdownLogRecord(
    string Phase,
    long EventId,
    string Severity,
    string Summary,
    string LikelyCause,
    string? ForegroundApp,
    DateTime StartedAtUtc,
    DateTime EndedAtUtc,
    double DurationSeconds,
    MetricSample TriggerSample) : AgentLogRecord("slowdown")
{
    public static SlowdownLogRecord FromEpisode(string phase, long eventId, PerformanceEvent episode) => new(
        phase,
        eventId,
        episode.Severity.ToString(),
        episode.Summary,
        episode.LikelyCause,
        episode.ForegroundApp,
        episode.StartedAtUtc.UtcDateTime,
        episode.EndedAtUtc.UtcDateTime,
        (episode.EndedAtUtc - episode.StartedAtUtc).TotalSeconds,
        episode.TriggerSample);
}

public sealed record AppLogRecord(
    string Category,
    string Level,
    int EventId,
    string Message,
    LoggedExceptionDetails? Exception) : AgentLogRecord("log");

public sealed record LoggedExceptionDetails(string Type, string Message, string? Stack);
