using System.Globalization;
using System.Windows.Media;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Core.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace PerformanceTracker.Desktop;

/// <summary>One drive card on the Storage tab.</summary>
public sealed class DriveRowViewModel(DriveSpaceSample sample, StorageTrend trend, IReadOnlyList<double?> history)
{
    private static readonly Brush OkBrush = Frozen(0x3F, 0xD5, 0xE6);
    private static readonly Brush LowBrush = Frozen(0xFD, 0xB0, 0x22);
    private static readonly Brush CriticalBrush = Frozen(0xF9, 0x70, 0x66);

    public StorageHealth Health { get; } = StorageAnalysis.Classify(sample);

    public string Title => sample.Drive;

    public string Label => string.IsNullOrWhiteSpace(sample.Label) ? "Local Disk" : sample.Label;

    public string FreeText => $"{StorageAnalysis.FormatBytes(sample.FreeBytes)} free of {StorageAnalysis.FormatBytes(sample.TotalBytes)}";

    public string UsedText => string.Create(CultureInfo.CurrentCulture, $"{sample.UsedPercent:F0}% used");

    public double UsedFraction => sample.UsedPercent / 100;

    public string HealthText => StorageAnalysis.DescribeHealth(Health);

    public Brush Accent => Health switch
    {
        StorageHealth.Critical => CriticalBrush,
        StorageHealth.Low => LowBrush,
        _ => OkBrush
    };

    public string TrendText => StorageAnalysis.DescribeTrend(trend);

    public string TrendToolTip => trend.BytesPerDay is double rate
        ? $"Fitted to the last week: about {StorageAnalysis.FormatBytes((long)Math.Abs(rate))} a day {(rate >= 0 ? "used" : "freed")}."
        : "Readings are taken every 10 minutes while the app runs.";

    /// <summary>Used percentage at the end of each of the last 30 days.</summary>
    public IReadOnlyList<double?> History { get; } = history;

    public bool HasHistory => History.Count(value => value is not null) >= 2;

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        SolidColorBrush brush = new(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>One measured folder (or the Recycle Bin) in the "What's using space" list.</summary>
public sealed class SpaceRowViewModel(SpaceUsage usage, long largestBytes)
{
    public SpaceUsage Usage { get; } = usage;

    public string Name => Usage.Location.Name;

    public string Description => Usage.Location.Description;

    public string SizeText => Usage.Incomplete && Usage.Bytes == 0
        ? "Couldn't read"
        : Usage.Incomplete
            ? $"{StorageAnalysis.FormatBytes(Usage.Bytes)}+"
            : StorageAnalysis.FormatBytes(Usage.Bytes);

    public string DetailText
    {
        get
        {
            string items = Usage.Location.Kind == SpaceLocationKind.RecycleBin ? "item" : "file";
            string count = string.Create(CultureInfo.CurrentCulture, $"{Usage.FileCount:N0} {items}{(Usage.FileCount == 1 ? "" : "s")}");
            return Usage.Incomplete
                ? Usage.Bytes == 0
                    ? "Windows didn't let this app look inside. Running as administrator may help."
                    : $"{count}. Some folders couldn't be read, so it may be more."
                : count;
        }
    }

    public double Fraction => largestBytes <= 0 ? 0 : Math.Clamp((double)Usage.Bytes / largestBytes, 0, 1);

    public string PathToolTip => string.Join(Environment.NewLine, Usage.Location.Paths.Take(12)) +
        (Usage.Location.Paths.Count > 12 ? $"{Environment.NewLine}…and {Usage.Location.Paths.Count - 12} more" : string.Empty);

    public bool CanEmpty => Usage.Location.Kind == SpaceLocationKind.RecycleBin && Usage.Bytes > 0;
}
