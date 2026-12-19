using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Infrastructure.Logging;

/// <summary>Queues local JSONL records without waiting for disk access.</summary>
public sealed class AgentLogWriter : IDisposable
{
    private const int BatchSize = 128;
    private const string FileDateFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    // The process inventory is separate from the system-level trigger metrics.
                    if (info.Type == typeof(MetricSample) &&
                        info.Properties.FirstOrDefault(property => property.Name == "processes") is { } inventory)
                    {
                        info.Properties.Remove(inventory);
                    }
                }
            }
        }
    };

    private readonly Channel<AgentLogRecord?>? _queue;
    private readonly Task _writer = Task.CompletedTask;
    private readonly ITimer? _maintenanceTimer;
    private readonly TimeProvider _clock;

    public AgentLogWriter(string databasePath, AgentLogSettings settings, RetentionSettings retention, TimeProvider? clock = null)
    {
        string fullDatabasePath = Path.GetFullPath(databasePath);
        DirectoryPath = Path.Combine(Path.GetDirectoryName(fullDatabasePath)!, "logs");
        IncludeMinuteRollups = settings.Enabled && settings.IncludeMinuteRollups;
        _clock = clock ?? TimeProvider.System;
        if (!settings.Enabled)
        {
            return;
        }

        AgentLogRetention windows = AgentLogRetention.FromSettings(retention, settings);
        _queue = Channel.CreateBounded<AgentLogRecord?>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        _writer = Task.Run(() => RunAsync(_queue.Reader, fullDatabasePath, windows));
        // Wake the writer even on quiet days with minute rollups disabled.
        _maintenanceTimer = _clock.CreateTimer(_ => _queue.Writer.TryWrite(null), null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
    }

    public string DirectoryPath { get; }

    public bool Enabled => _queue is not null;

    public bool IncludeMinuteRollups { get; }

    public void Write(AgentLogRecord record) => _queue?.Writer.TryWrite(record);

    /// <summary>Stops accepting records and waits for queued writes to finish.</summary>
    public Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        Dispose();
        return _writer.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        _maintenanceTimer?.Dispose();
        _queue?.Writer.TryComplete();
    }

    private async Task RunAsync(ChannelReader<AgentLogRecord?> reader, string databasePath, AgentLogRetention retention)
    {
        TryFileOperation(() =>
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(Path.Combine(DirectoryPath, "README.md"), AgentLogReadme.Build(databasePath, retention));
        });

        DateOnly lastMaintenance = GetLocalDay(_clock.GetUtcNow().UtcDateTime);
        Prune(lastMaintenance, retention.AgentLogRetentionDays);
        DateTimeOffset retryAfter = DateTimeOffset.MinValue;
        List<AgentLogRecord> batch = new(BatchSize);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            for (int count = 0; count < BatchSize && reader.TryRead(out AgentLogRecord? record); count++)
            {
                if (record is not null)
                {
                    batch.Add(record);
                }
            }

            DateTimeOffset now = _clock.GetUtcNow();
            DateOnly today = GetLocalDay(now.UtcDateTime);
            if (today != lastMaintenance)
            {
                Prune(today, retention.AgentLogRetentionDays);
                lastMaintenance = today;
            }

            if (batch.Count > 0 && now >= retryAfter && !TryFileOperation(() => Append(batch)))
            {
                // Back off when the disk is full, busy, or inaccessible.
                retryAfter = now.AddSeconds(30);
            }

            batch.Clear();
        }
    }

    private void Append(List<AgentLogRecord> batch)
    {
        Directory.CreateDirectory(DirectoryPath);
        foreach (var day in batch.GroupBy(record => GetLocalDay(record.Ts)))
        {
            string path = Path.Combine(DirectoryPath, GetFileName(day.Key));
            using FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using StreamWriter writer = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { NewLine = "\n" };
            foreach (AgentLogRecord record in day)
            {
                string json;
                try
                {
                    json = JsonSerializer.Serialize(record, record.GetType(), JsonOptions);
                }
                catch (ArgumentException)
                {
                    // An invalid metric (for example NaN) must not drop the rest of the batch.
                    continue;
                }

                writer.WriteLine(json);
            }
        }
    }

    internal static string GetFileName(DateOnly day) =>
        $"perf-{day.ToString(FileDateFormat, CultureInfo.InvariantCulture)}.jsonl";

    private DateOnly GetLocalDay(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, _clock.LocalTimeZone));

    private void Prune(DateOnly today, int retentionDays)
    {
        DateOnly cutoff = today.AddDays(-Math.Min(retentionDays, today.DayNumber));
        TryFileOperation(() =>
        {
            foreach (string path in Directory.EnumerateFiles(DirectoryPath, "perf-*.jsonl"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (name.StartsWith("perf-", StringComparison.Ordinal) &&
                    DateOnly.TryParseExact(name.AsSpan(5), FileDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) &&
                    day < cutoff)
                {
                    TryFileOperation(() => File.Delete(path));
                }
            }
        });
    }

    private static bool TryFileOperation(Action operation)
    {
        try
        {
            operation();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Logging is best-effort. Reporting failures through ILogger would recurse.
            return false;
        }
    }
}
