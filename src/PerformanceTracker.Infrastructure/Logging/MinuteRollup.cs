using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Infrastructure.Logging;

public sealed record MinuteMetric(double Avg, double Max);

public sealed record MinuteLogRecord(DateTime MinuteStartedAtUtc, int SampleCount) : AgentLogRecord("minute")
{
    public MinuteMetric? CpuUsagePercent { get; init; }

    public MinuteMetric? MemoryUsedPercent { get; init; }

    public MinuteMetric? CommitUsedPercent { get; init; }

    public MinuteMetric? DiskActiveTimePercent { get; init; }

    public MinuteMetric? DiskQueueLength { get; init; }

    public MinuteMetric? DiskAverageResponseMs { get; init; }

    public MinuteMetric? GpuUsagePercent { get; init; }

    public MinuteMetric? GpuMemoryUsedPercent { get; init; }

    public MinuteMetric? NetworkReceiveKbps { get; init; }

    public MinuteMetric? NetworkSendKbps { get; init; }

    public long MinAvailableMemoryMb { get; init; }

    public string? ForegroundApp { get; init; }

    public string? TopProcessName { get; init; }

    public double? TopProcessMemoryMb { get; init; }
}

/// <summary>Collects readings into UTC clock minutes and returns each bucket when it closes.</summary>
public sealed class MinuteRollup
{
    private readonly List<(MetricSample Sample, string? ForegroundApp)> _samples = [];
    private DateTime _minute;

    public MinuteLogRecord? Add(MetricSample sample, string? foregroundApp)
    {
        DateTime minute = sample.TimestampUtc.UtcDateTime;
        minute = minute.AddTicks(-(minute.Ticks % TimeSpan.TicksPerMinute));
        MinuteLogRecord? completed = minute != _minute ? Flush() : null;
        _minute = minute;
        _samples.Add((sample, foregroundApp));
        return completed;
    }

    /// <summary>Closes the current bucket, including a partial minute at shutdown.</summary>
    public MinuteLogRecord? Flush()
    {
        if (_samples.Count == 0)
        {
            return null;
        }

        MetricSample last = _samples[^1].Sample;
        MinuteLogRecord result = new(_minute, _samples.Count)
        {
            CpuUsagePercent = Summarize(sample => sample.CpuUsagePercent),
            MemoryUsedPercent = Summarize(sample => sample.MemoryUsedPercent),
            CommitUsedPercent = Summarize(sample => sample.CommitUsedPercent),
            DiskActiveTimePercent = Summarize(sample => sample.DiskActiveTimePercent),
            DiskQueueLength = Summarize(sample => sample.DiskQueueLength),
            DiskAverageResponseMs = Summarize(sample => sample.DiskAverageResponseMs),
            GpuUsagePercent = Summarize(sample => sample.GpuUsagePercent),
            GpuMemoryUsedPercent = Summarize(sample => sample.GpuMemoryUsedPercent),
            NetworkReceiveKbps = Summarize(sample => sample.NetworkReceiveKbps),
            NetworkSendKbps = Summarize(sample => sample.NetworkSendKbps),
            MinAvailableMemoryMb = _samples.Min(reading => reading.Sample.AvailableMemoryMb),
            ForegroundApp = _samples.Where(reading => !string.IsNullOrWhiteSpace(reading.ForegroundApp))
                .GroupBy(reading => reading.ForegroundApp, StringComparer.OrdinalIgnoreCase)
                .MaxBy(group => group.Count())?.Key,
            TopProcessName = last.TopProcessName,
            TopProcessMemoryMb = last.TopProcessMemoryMb
        };
        _samples.Clear();
        return result;
    }

    private MinuteMetric? Summarize(Func<MetricSample, double?> getValue)
    {
        double sum = 0;
        double max = double.NegativeInfinity;
        int count = 0;
        foreach ((MetricSample sample, _) in _samples)
        {
            if (getValue(sample) is double value && double.IsFinite(value))
            {
                sum += value;
                max = Math.Max(max, value);
                count++;
            }
        }

        return count == 0 ? null : new MinuteMetric(sum / count, max);
    }
}
