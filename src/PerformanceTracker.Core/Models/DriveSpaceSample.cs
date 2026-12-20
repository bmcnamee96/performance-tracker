namespace PerformanceTracker.Core.Models;

/// <summary>How full one drive was at one moment, e.g. C: with 52 GB free of 476 GB.</summary>
public sealed record DriveSpaceSample(DateTimeOffset TimestampUtc, string Drive, string Label, long TotalBytes, long FreeBytes)
{
    public long UsedBytes => Math.Max(TotalBytes - FreeBytes, 0);

    public double UsedPercent => TotalBytes <= 0 ? 0 : Math.Clamp(UsedBytes * 100d / TotalBytes, 0, 100);

    public double FreePercent => 100 - UsedPercent;
}
