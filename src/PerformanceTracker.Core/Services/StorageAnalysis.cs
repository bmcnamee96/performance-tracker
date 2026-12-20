using System.Globalization;
using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Core.Services;

public enum StorageHealth
{
    Ok,
    Low,
    Critical
}

/// <summary>How a drive's used space has been changing.</summary>
/// <param name="UsedChangeLastDay">Bytes added (negative: freed) over about the last day, when the history reaches back that far.</param>
/// <param name="UsedChangeLastWeek">Bytes added over about the last week, when the history reaches back that far.</param>
/// <param name="BytesPerDay">Steady growth rate fitted to the last week, when there is at least a day of history.</param>
/// <param name="DaysUntilFull">Days until no space is left at <paramref name="BytesPerDay"/>, when space is being used up.</param>
public sealed record StorageTrend(long? UsedChangeLastDay, long? UsedChangeLastWeek, double? BytesPerDay, double? DaysUntilFull)
{
    public static StorageTrend None { get; } = new(null, null, null, null);
}

/// <summary>Pure logic behind the Storage tab: how full a drive is, how fast it is filling, and how to say so.</summary>
public static class StorageAnalysis
{
    public const long GiB = 1024L * 1024 * 1024;

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <summary>
    /// Low below 20 GB or 10% free, critical below 5 GB or 5% free. The percentage only counts on drives where it is
    /// a modest amount of space: 10% of a 4 TB drive is still plenty.
    /// </summary>
    public static StorageHealth Classify(DriveSpaceSample sample)
    {
        if (sample.TotalBytes <= 0)
        {
            return StorageHealth.Ok;
        }

        if (sample.FreeBytes < 5 * GiB || (sample.FreePercent < 5 && sample.FreeBytes < 50 * GiB))
        {
            return StorageHealth.Critical;
        }

        return sample.FreeBytes < 20 * GiB || (sample.FreePercent < 10 && sample.FreeBytes < 100 * GiB)
            ? StorageHealth.Low
            : StorageHealth.Ok;
    }

    /// <summary>Works out the trend for one drive from its history (any order), ending at <paramref name="latest"/>.</summary>
    public static StorageTrend Trend(IReadOnlyList<DriveSpaceSample> history, DriveSpaceSample latest)
    {
        DriveSpaceSample[] ordered = history
            .Where(sample => sample.TimestampUtc <= latest.TimestampUtc)
            .Append(latest)
            .OrderBy(sample => sample.TimestampUtc)
            .ToArray();
        if (ordered.Length < 2)
        {
            return StorageTrend.None;
        }

        double? rate = GrowthPerDay(ordered.Where(sample => sample.TimestampUtc >= latest.TimestampUtc - Week).ToArray());
        double? daysUntilFull = rate is > 0 ? latest.FreeBytes / rate.Value : null;
        return new StorageTrend(ChangeOver(ordered, latest, Day), ChangeOver(ordered, latest, Week), rate, daysUntilFull);
    }

    /// <summary>
    /// One value per day for the last <paramref name="days"/> days, oldest first: the used percentage at the end of
    /// that day, or null when nothing was recorded.
    /// </summary>
    public static IReadOnlyList<double?> DailyUsedPercent(IReadOnlyList<DriveSpaceSample> history, DateTimeOffset now, int days)
    {
        double?[] values = new double?[Math.Max(days, 0)];
        DateTimeOffset start = now - TimeSpan.FromDays(days);
        foreach (DriveSpaceSample sample in history.OrderBy(sample => sample.TimestampUtc))
        {
            if (sample.TimestampUtc < start || sample.TimestampUtc > now)
            {
                continue;
            }

            int index = Math.Min((int)((sample.TimestampUtc - start) / Day), values.Length - 1);
            values[index] = sample.UsedPercent;
        }

        return values;
    }

    /// <summary>A one-line description of the trend, e.g. "+1.2 GB today · +6.0 GB this week · full in about 40 days".</summary>
    public static string DescribeTrend(StorageTrend trend)
    {
        List<string> parts = [];
        if (trend.UsedChangeLastDay is long day)
        {
            parts.Add($"{FormatChange(day)} in the last day");
        }

        if (trend.UsedChangeLastWeek is long week)
        {
            parts.Add($"{FormatChange(week)} this week");
        }

        if (trend.DaysUntilFull is double daysLeft && daysLeft < 365)
        {
            parts.Add(daysLeft < 1 ? "could fill up within a day at this pace" : $"full in about {FormatDays(daysLeft)} at this pace");
        }

        return parts.Count == 0 ? "Tracking started. Changes show here once there is a day of history." : string.Join(" · ", parts);
    }

    public static string DescribeHealth(StorageHealth health) => health switch
    {
        StorageHealth.Critical => "Almost full",
        StorageHealth.Low => "Running low",
        _ => "Plenty of space"
    };

    /// <summary>Formats a size the way Explorer does, in powers of 1024: "640 MB", "12.4 GB", "1.82 TB".</summary>
    public static string FormatBytes(long bytes)
    {
        double value = Math.Abs((double)bytes);
        string sign = bytes < 0 ? "-" : string.Empty;
        string text = value switch
        {
            >= 1024d * GiB => string.Create(CultureInfo.CurrentCulture, $"{value / (1024d * GiB):F2} TB"),
            >= GiB => string.Create(CultureInfo.CurrentCulture, $"{value / GiB:F1} GB"),
            >= 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{value / (1024 * 1024):F0} MB"),
            >= 1024 => string.Create(CultureInfo.CurrentCulture, $"{value / 1024:F0} KB"),
            _ => string.Create(CultureInfo.CurrentCulture, $"{value:F0} bytes")
        };
        return sign + text;
    }

    /// <summary>"+1.2 GB used", "2.0 GB freed" or "no change". Changes under 50 MB count as no change.</summary>
    public static string FormatChange(long bytes) =>
        Math.Abs(bytes) < 50L * 1024 * 1024 ? "no change"
        : bytes > 0 ? $"+{FormatBytes(bytes)} used"
        : $"{FormatBytes(-bytes)} freed";

    private static long? ChangeOver(DriveSpaceSample[] ordered, DriveSpaceSample latest, TimeSpan window)
    {
        // The oldest reading inside the window, as long as it covers most of the window.
        DriveSpaceSample? baseline = ordered.FirstOrDefault(sample => sample.TimestampUtc >= latest.TimestampUtc - window);
        if (baseline is null || latest.TimestampUtc - baseline.TimestampUtc < window * 0.75)
        {
            return null;
        }

        return latest.UsedBytes - baseline.UsedBytes;
    }

    /// <summary>Least-squares slope of used bytes against time, in bytes per day. Needs a day of history.</summary>
    private static double? GrowthPerDay(DriveSpaceSample[] samples)
    {
        if (samples.Length < 3 || samples[^1].TimestampUtc - samples[0].TimestampUtc < Day)
        {
            return null;
        }

        DateTimeOffset origin = samples[0].TimestampUtc;
        double meanX = samples.Average(sample => (sample.TimestampUtc - origin).TotalDays);
        double meanY = samples.Average(sample => (double)sample.UsedBytes);
        double covariance = 0;
        double variance = 0;
        foreach (DriveSpaceSample sample in samples)
        {
            double dx = (sample.TimestampUtc - origin).TotalDays - meanX;
            covariance += dx * (sample.UsedBytes - meanY);
            variance += dx * dx;
        }

        return variance <= 0 ? null : covariance / variance;
    }

    private static string FormatDays(double days) =>
        days >= 60 ? $"{Math.Round(days / 30)} months"
        : days >= 1.5 ? $"{Math.Round(days)} days"
        : "1 day";
}
