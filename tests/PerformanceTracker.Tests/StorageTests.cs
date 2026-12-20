using Microsoft.Data.Sqlite;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Core.Services;
using PerformanceTracker.Infrastructure.Services;
using PerformanceTracker.Infrastructure.Storage;
using Xunit;

namespace PerformanceTracker.Tests;

public sealed class StorageTests
{
    private const long GiB = StorageAnalysis.GiB;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static DriveSpaceSample Sample(TimeSpan ago, long freeBytes, long totalBytes = 500 * GiB) =>
        new(Now - ago, "C:", "Windows", totalBytes, freeBytes);

    [Theory]
    [InlineData(500, 100, StorageHealth.Ok)]
    [InlineData(500, 30, StorageHealth.Low)] // 6% free.
    [InlineData(500, 19, StorageHealth.Critical)] // Under 4% free.
    [InlineData(500, 4, StorageHealth.Critical)]
    [InlineData(4000, 300, StorageHealth.Ok)] // 7.5% free of 4 TB is still plenty.
    [InlineData(200, 18, StorageHealth.Low)]
    [InlineData(128, 6, StorageHealth.Critical)] // Under 5% on a small drive.
    public void ClassifiesByFreeSpaceAndShareOnSmallerDrives(long totalGb, long freeGb, StorageHealth expected) =>
        Assert.Equal(expected, StorageAnalysis.Classify(Sample(TimeSpan.Zero, freeGb * GiB, totalGb * GiB)));

    [Fact]
    public void TrendReportsDailyAndWeeklyChangeAndProjectsWhenFull()
    {
        // Used space grows by 2 GB a day, sampled every 6 hours for 8 days.
        List<DriveSpaceSample> history = [];
        for (int hours = 8 * 24; hours > 0; hours -= 6)
        {
            history.Add(Sample(TimeSpan.FromHours(hours), 100 * GiB + hours * GiB / 12));
        }

        DriveSpaceSample latest = Sample(TimeSpan.Zero, 100 * GiB);
        StorageTrend trend = StorageAnalysis.Trend(history, latest);

        Assert.Equal(2 * GiB, trend.UsedChangeLastDay);
        Assert.Equal(14 * GiB, trend.UsedChangeLastWeek);
        Assert.Equal(2d * GiB, trend.BytesPerDay!.Value, 3);
        Assert.Equal(50, trend.DaysUntilFull!.Value, 3);
        using (new CultureScope("en-US"))
        {
            Assert.Equal("+2.0 GB used in the last day · +14.0 GB used this week · full in about 50 days at this pace",
                StorageAnalysis.DescribeTrend(trend));
        }
    }

    [Fact]
    public void TrendNeedsEnoughHistoryAndDoesNotProjectWhenSpaceIsFreed()
    {
        DriveSpaceSample latest = Sample(TimeSpan.Zero, 100 * GiB);
        StorageTrend shortHistory = StorageAnalysis.Trend([Sample(TimeSpan.FromHours(2), 101 * GiB)], latest);
        Assert.Null(shortHistory.UsedChangeLastDay);
        Assert.Null(shortHistory.BytesPerDay);
        Assert.StartsWith("Tracking started", StorageAnalysis.DescribeTrend(shortHistory), StringComparison.Ordinal);

        StorageTrend freeing = StorageAnalysis.Trend(
            [Sample(TimeSpan.FromHours(30), 90 * GiB), Sample(TimeSpan.FromHours(20), 95 * GiB)], latest);
        Assert.Equal(-5 * GiB, freeing.UsedChangeLastDay);
        Assert.True(freeing.BytesPerDay < 0);
        Assert.Null(freeing.DaysUntilFull);
        using (new CultureScope("en-US"))
        {
            Assert.Equal("5.0 GB freed in the last day", StorageAnalysis.DescribeTrend(freeing));
        }
    }

    [Fact]
    public void DailyUsedPercentKeepsTheLastReadingOfEachDay()
    {
        IReadOnlyList<double?> days = StorageAnalysis.DailyUsedPercent(
        [
            Sample(TimeSpan.FromDays(2.5), 400 * GiB),
            Sample(TimeSpan.FromDays(2.2), 300 * GiB),
            Sample(TimeSpan.FromHours(1), 100 * GiB),
            Sample(TimeSpan.FromDays(40), 0)
        ], Now, 3);

        Assert.Equal(new double?[] { 40, null, 80 }, days);
    }

    [Theory]
    [InlineData(512L * 1024 * 1024, "512 MB")]
    [InlineData(12L * 1024 * 1024 * 1024 + 429496730, "12.4 GB")]
    [InlineData(2L * 1024 * 1024 * 1024 * 1024, "2.00 TB")]
    [InlineData(-3L * 1024 * 1024 * 1024, "-3.0 GB")]
    public void FormatsSizesInPowersOf1024(long bytes, string expected)
    {
        using (new CultureScope("en-US"))
        {
            Assert.Equal(expected, StorageAnalysis.FormatBytes(bytes));
        }
    }

    [Fact]
    public void LowSpaceAlertsOnceThenOnlyWhenWorseOrAfterADay()
    {
        AlertRules rules = new();
        Assert.False(rules.LowSpace(Now, "C:", StorageHealth.Ok, quiet: false));
        Assert.False(rules.LowSpace(Now, "C:", StorageHealth.Low, quiet: true));
        Assert.True(rules.LowSpace(Now, "C:", StorageHealth.Low, quiet: false));
        Assert.False(rules.LowSpace(Now.AddHours(1), "C:", StorageHealth.Low, quiet: false));
        Assert.False(rules.LowSpace(Now.AddHours(2), "C:", StorageHealth.Ok, quiet: false));
        Assert.False(rules.LowSpace(Now.AddHours(3), "c:", StorageHealth.Low, quiet: false));
        Assert.True(rules.LowSpace(Now.AddHours(4), "C:", StorageHealth.Critical, quiet: false));
        Assert.True(rules.LowSpace(Now.AddHours(4), "D:", StorageHealth.Low, quiet: false));
        Assert.True(rules.LowSpace(Now.AddHours(29), "C:", StorageHealth.Critical, quiet: false));
    }

    [Fact]
    public void StoresOneDriveReadingPerMinuteAndPrunesOldOnes()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        SqliteSampleRepository repository = new(databasePath);
        try
        {
            Assert.Empty(repository.ReadDriveSpaceSamples(Now.AddDays(-1)));
            DriveSpaceSample old = Sample(TimeSpan.FromDays(100), 200 * GiB);
            DriveSpaceSample current = Sample(TimeSpan.Zero, 100 * GiB);
            repository.SaveDriveSpaceSamples([old, current, current with { Drive = "D:", Label = "" }], null);
            repository.SaveDriveSpaceSamples([current with { TimestampUtc = Now.AddSeconds(20), FreeBytes = 99 * GiB }], Now.AddDays(-90));

            IReadOnlyList<DriveSpaceSample> stored = repository.ReadDriveSpaceSamples(Now.AddDays(-200));
            Assert.Equal(2, stored.Count);
            Assert.Contains(current with { FreeBytes = 99 * GiB }, stored);
            Assert.Contains(current with { Drive = "D:", Label = "" }, stored);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public void ScannerMeasuresFoldersSkipsMissingOnesAndPicksTheBiggest()
    {
        string root = Path.Combine(Path.GetTempPath(), $"storage-{Guid.NewGuid():N}");
        try
        {
            string profile = Path.Combine(root, "user");
            string local = Path.Combine(profile, "AppData", "Local");
            string roaming = Path.Combine(profile, "AppData", "Roaming");
            Write(Path.Combine(local, "npm-cache", "a.bin"), 1000);
            Write(Path.Combine(local, "npm-cache", "nested", "b.bin"), 500);
            Write(Path.Combine(local, "BigApp", "data.bin"), 3000);
            Write(Path.Combine(roaming, "Chat", "log.bin"), 10);
            Write(Path.Combine(profile, "Downloads", "setup.exe"), 2000);
            Write(Path.Combine(profile, "Projects", "src.bin"), 700);
            Write(Path.Combine(local, "wsl", "distro", "ext4.vhdx"), 4000);
            Write(Path.Combine(local, "wsl", "distro", "notes.txt"), 5);
            string temp = Path.Combine(root, "temp");
            Directory.CreateDirectory(temp);

            StorageScanner scanner = new(new StorageRoots(profile, local, roaming, temp, Path.Combine(root, "windows"),
                Path.Combine(root, "tracker"), []));

            IReadOnlyList<SpaceLocation> known = scanner.KnownLocations();
            SpaceLocation npm = Assert.Single(known, location => location.Name == "npm cache");
            Assert.DoesNotContain(known, location => location.Name == "Windows Update downloads");
            Assert.Contains(known, location => location.Kind == SpaceLocationKind.RecycleBin);

            SpaceUsage npmUsage = scanner.Measure(npm, CancellationToken.None);
            Assert.Equal(1500, npmUsage.Bytes);
            Assert.Equal(2, npmUsage.FileCount);
            Assert.False(npmUsage.Incomplete);

            IReadOnlyList<SpaceLocation> candidates = scanner.UserFolderCandidates(known);
            Assert.Equal(
                new[] { Path.Combine("AppData", "Local", "BigApp"), Path.Combine("AppData", "Local", "wsl"), Path.Combine("AppData", "Roaming", "Chat"), "Projects" },
                candidates.Select(location => location.Name).Order(StringComparer.Ordinal));

            // The disk image is counted under "WSL and Docker disks", so the folder holding it leaves it out.
            SpaceLocation disks = Assert.Single(known, location => location.Name == "WSL and Docker disks");
            Assert.Equal(4000, scanner.Measure(disks, CancellationToken.None).Bytes);
            SpaceLocation wslFolder = Assert.Single(candidates, location => location.Name.EndsWith("wsl", StringComparison.Ordinal));
            Assert.Equal(5, scanner.Measure(wslFolder, CancellationToken.None).Bytes);

            SpaceUsage missing = scanner.Measure(npm with { Paths = [Path.Combine(root, "gone")] }, CancellationToken.None);
            Assert.True(missing.Incomplete);
            Assert.Equal(0, missing.Bytes);

            SpaceUsage[] measured = candidates.Select(location => scanner.Measure(location, CancellationToken.None))
                .Select(usage => usage with { Bytes = usage.Bytes * 100_000 })
                .ToArray();
            Assert.Equal(new[] { Path.Combine("AppData", "Local", "BigApp") }, StorageScanner.Biggest(measured).Select(usage => usage.Location.Name));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Write(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo _previous = System.Globalization.CultureInfo.CurrentCulture;

        public CultureScope(string name) => System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(name);

        public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = _previous;
    }
}
