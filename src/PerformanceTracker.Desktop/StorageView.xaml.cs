using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Core.Services;
using PerformanceTracker.Desktop.Services;
using PerformanceTracker.Infrastructure.Services;
using PerformanceTracker.Infrastructure.Storage;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;

namespace PerformanceTracker.Desktop;

public partial class StorageView : UserControl
{
    private const int HistoryDays = 30;

    private readonly SqliteSampleRepository _repository;
    private readonly StorageScanner _scanner;
    private readonly DispatcherTimer _timer;
    private readonly List<SpaceUsage> _results = [];
    private CancellationTokenSource? _scan;
    private bool _refreshing;

    public StorageView(SqliteSampleRepository repository, StorageScanner scanner, DriveSpaceWorker worker)
    {
        InitializeComponent();
        _repository = repository;
        _scanner = scanner;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _timer.Tick += async (_, _) => await RefreshDrivesAsync();
        worker.Sampled += (_, _) => Dispatcher.InvokeAsync(async () =>
        {
            if (IsVisible)
            {
                await RefreshDrivesAsync();
            }
        });
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible)
            {
                _timer.Start();
                await RefreshDrivesAsync();
            }
            else
            {
                _timer.Stop();
            }
        };
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshDrivesAsync();

    private async Task RefreshDrivesAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            (IReadOnlyList<DriveSpaceSample> drives, IReadOnlyList<DriveSpaceSample> history) = await Task.Run(() =>
                (StorageScanner.ReadDrives(now), _repository.ReadDriveSpaceSamples(now.AddDays(-HistoryDays))));

            DriveRowViewModel[] rows = drives.Select(drive =>
            {
                DriveSpaceSample[] past = history.Where(sample => string.Equals(sample.Drive, drive.Drive, StringComparison.OrdinalIgnoreCase)).ToArray();
                return new DriveRowViewModel(drive, StorageAnalysis.Trend(past, drive),
                    StorageAnalysis.DailyUsedPercent([.. past, drive], now, HistoryDays));
            }).ToArray();
            Drives.ItemsSource = rows;
            Summary.Text = BuildSummary(drives);
            Status.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Couldn't read drive history. {ex.Message}");
        }
        finally
        {
            _refreshing = false;
        }
    }

    private static string BuildSummary(IReadOnlyList<DriveSpaceSample> drives)
    {
        if (drives.Count == 0)
        {
            return "No drives found.";
        }

        DriveSpaceSample? worst = drives
            .Where(drive => StorageAnalysis.Classify(drive) != StorageHealth.Ok)
            .OrderByDescending(StorageAnalysis.Classify)
            .ThenBy(drive => drive.FreeBytes)
            .FirstOrDefault();
        if (worst is not null)
        {
            string state = StorageAnalysis.Classify(worst) == StorageHealth.Critical ? "almost full" : "running low on space";
            return $"{worst.Drive} is {state}: {StorageAnalysis.FormatBytes(worst.FreeBytes)} free.";
        }

        if (drives.Count == 1)
        {
            return $"{drives[0].Drive} has {StorageAnalysis.FormatBytes(drives[0].FreeBytes)} free of {StorageAnalysis.FormatBytes(drives[0].TotalBytes)}.";
        }

        long free = drives.Sum(drive => drive.FreeBytes);
        long total = drives.Sum(drive => drive.TotalBytes);
        return $"{drives.Count} drives with {StorageAnalysis.FormatBytes(free)} free of {StorageAnalysis.FormatBytes(total)} in all.";
    }

    private async void ScanClick(object sender, RoutedEventArgs e)
    {
        if (_scan is not null)
        {
            return;
        }

        using CancellationTokenSource scan = new();
        _scan = scan;
        ScanButton.IsEnabled = false;
        StopButton.Visibility = Visibility.Visible;
        ScanProgress.Visibility = Visibility.Visible;
        ScanProgress.Value = 0;
        ScanStatus.Text = "Finding folders...";
        _results.Clear();
        ShowResults();

        Stopwatch elapsed = Stopwatch.StartNew();
        int measured = 0;
        try
        {
            SpaceLocation[] locations = await Task.Run(() =>
            {
                IReadOnlyList<SpaceLocation> known = _scanner.KnownLocations();
                return known.Concat(_scanner.UserFolderCandidates(known)).ToArray();
            });
            ScanProgress.Maximum = Math.Max(locations.Length, 1);
            foreach (SpaceLocation location in locations)
            {
                string measuring = $"Measuring {location.Name}... ({measured + 1} of {locations.Length})";
                ScanStatus.Text = measuring;
                Progress<long> soFar = new(bytes =>
                {
                    if (ReferenceEquals(_scan, scan))
                    {
                        ScanStatus.Text = $"{measuring} {StorageAnalysis.FormatBytes(bytes)} so far";
                    }
                });
                SpaceUsage usage = await Task.Run(() => _scanner.Measure(location, scan.Token, soFar), scan.Token);
                _results.Add(usage);
                measured++;
                ScanProgress.Value = measured;
                ShowResults();
            }

            long clearable = _results.Where(usage => usage.Location.Group == SpaceGroup.Cleanable).Sum(usage => usage.Bytes);
            ScanStatus.Text = $"Scanned {measured} places in {elapsed.Elapsed.TotalSeconds:F0} seconds. " +
                $"About {StorageAnalysis.FormatBytes(clearable)} is in caches, temporary files and the Recycle Bin.";
        }
        catch (OperationCanceledException)
        {
            ScanStatus.Text = $"Stopped after measuring {measured} places.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ScanStatus.Text = $"The scan stopped early. {ex.Message}";
        }
        finally
        {
            _scan = null;
            ScanButton.IsEnabled = true;
            ScanButton.Content = "Scan again";
            StopButton.Visibility = Visibility.Collapsed;
            ScanProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void StopClick(object sender, RoutedEventArgs e) => _scan?.Cancel();

    private void ShowResults()
    {
        SpaceUsage[] shown = _results
            .Where(usage => usage.Bytes > 0 || usage.Incomplete || usage.Location.Kind == SpaceLocationKind.RecycleBin)
            .ToArray();
        IReadOnlyList<SpaceUsage> biggest = StorageScanner.Biggest(shown.Where(usage => usage.Location.Group == SpaceGroup.BiggestFolders));
        long largest = shown.Where(usage => usage.Location.Group != SpaceGroup.BiggestFolders).Concat(biggest)
            .Select(usage => usage.Bytes).DefaultIfEmpty(0).Max();

        SpaceRowViewModel[] Rows(IEnumerable<SpaceUsage> usages) =>
            usages.OrderByDescending(usage => usage.Bytes).Select(usage => new SpaceRowViewModel(usage, largest)).ToArray();

        Fill(CleanableSection, CleanableList, Rows(shown.Where(usage => usage.Location.Group == SpaceGroup.Cleanable)));
        Fill(YourFilesSection, YourFilesList, Rows(shown.Where(usage => usage.Location.Group == SpaceGroup.YourFiles)));
        Fill(BiggestSection, BiggestList, Rows(biggest));
    }

    private static void Fill(FrameworkElement section, System.Windows.Controls.ItemsControl list, SpaceRowViewModel[] rows)
    {
        list.ItemsSource = rows;
        section.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenLocationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpaceRowViewModel row })
        {
            return;
        }

        string path = row.Usage.Location.Paths[0];
        string arguments = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
        try
        {
            using Process? explorer = Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            ShowStatus($"Couldn't open {row.Name}. {ex.Message}");
        }
    }

    private async void EmptyRecycleBinClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpaceRowViewModel row } ||
            MessageBox.Show(Window.GetWindow(this),
                $"This permanently deletes {row.DetailText.ToLowerInvariant().TrimEnd('.')} ({row.SizeText}) from the Recycle Bin on every drive. " +
                "They can't be restored afterwards.",
                "Empty the Recycle Bin?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await Task.Run(() => StorageScanner.EmptyRecycleBin(0));
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException)
        {
            ShowStatus($"Couldn't empty the Recycle Bin. {ex.Message}");
        }

        SpaceUsage updated = await Task.Run(() => _scanner.Measure(row.Usage.Location, CancellationToken.None));
        int index = _results.IndexOf(row.Usage);
        if (index >= 0)
        {
            _results[index] = updated;
        }

        ShowResults();
        await RefreshDrivesAsync();
    }

    private void StorageSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            using Process? settings = Process.Start(new ProcessStartInfo("ms-settings:storagesense") { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            ShowStatus($"Couldn't open Windows storage settings. {ex.Message}");
        }
    }

    private void ShowStatus(string message)
    {
        Status.Text = message;
        Status.Visibility = Visibility.Visible;
    }
}
