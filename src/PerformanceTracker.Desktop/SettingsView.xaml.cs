using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using Microsoft.Extensions.Options;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Desktop.Services;
using PerformanceTracker.Infrastructure.Logging;
using UserControl = System.Windows.Controls.UserControl;

namespace PerformanceTracker.Desktop;

/// <summary>Notifications, startup, what counts as a slowdown, and where data is kept.</summary>
public partial class SettingsView : UserControl
{
    private readonly UserSettingsStore _settings;
    private readonly AlertService _alerts;
    private readonly AgentAnalysisDialogService _analysis;
    private readonly string _dataFolder;
    private readonly string _logsFolder;
    private bool _loading = true;

    public SettingsView(
        UserSettingsStore settings,
        AlertService alerts,
        AgentLogWriter agentLog,
        AgentAnalysisDialogService analysis,
        IOptions<CollectorSettings> collector,
        IOptions<RetentionSettings> retention)
    {
        InitializeComponent();
        _settings = settings;
        _alerts = alerts;
        _analysis = analysis;
        _logsFolder = agentLog.DirectoryPath;
        _dataFolder = Path.GetDirectoryName(_logsFolder)!;
        LogsPath.Text = _logsFolder;
        LogsStatus.Text = agentLog.Enabled ? string.Empty : "Log export is disabled.";

        MemoryAlert.IsChecked = settings.Current.Memory;
        GrowthAlert.IsChecked = settings.Current.Growth;
        LowDiskAlert.IsChecked = settings.Current.LowDiskSpace;
        Threshold.Value = Math.Clamp(settings.Current.Threshold, (int)Threshold.Minimum, (int)Threshold.Maximum);
        UpdateThresholdRow();

        CollectorSettings c = collector.Value;
        CpuRule.Text = $"Over {c.CpuHighPercent:F0}% for {c.CpuHighDurationSeconds} seconds";
        MemoryRule.Text = $"Over {c.MemoryHighPercent:F0}% in use";
        DiskRule.Text = $"Busy over {c.DiskActiveHighPercent:F0}% and slow to respond";
        IntervalRule.Text = $"Every {c.SampleIntervalSeconds} seconds";

        RetentionSettings r = retention.Value;
        EventRetention.Text = $"Kept {Days(r.EventRetentionDays)}";
        AppRetention.Text = $"Kept {Days(r.AppMemoryRetentionDays)}";
        SummaryRetention.Text = $"Kept {Days(r.DailySummaryRetentionDays)}";
        DriveRetention.Text = $"Kept {Days(r.DriveSpaceRetentionDays)}";
        SampleRetention.Text = r.RawSampleRetentionHours % 24 == 0
            ? $"Kept {Days(r.RawSampleRetentionHours / 24)}"
            : $"Kept {r.RawSampleRetentionHours} hours";

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                RefreshLiveValues();
            }
        };
        _loading = false;
    }

    private void RefreshLiveValues()
    {
        try
        {
            LaunchAtSignIn.IsChecked = Services.LaunchAtSignIn.IsEnabled;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            LaunchAtSignIn.IsEnabled = false;
            ShowLaunchStatus($"Couldn't check startup settings. {ex.Message}");
        }

        try
        {
            long bytes = Directory.Exists(_dataFolder)
                ? new DirectoryInfo(_dataFolder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length)
                : 0;
            DataSize.Text = AppRowViewModel.FormatBytes(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataSize.Text = "Unknown";
        }
    }

    private void AlertChanged(object sender, RoutedEventArgs e)
    {
        UpdateThresholdRow();
        SaveAlerts();
    }

    private void ThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThresholdText is null)
        {
            return;
        }

        ThresholdText.Text = $"{e.NewValue:F0}% full";
        SaveAlerts();
    }

    private void UpdateThresholdRow() =>
        ThresholdRow.Opacity = MemoryAlert.IsChecked == true ? 1 : 0.4;

    private void SaveAlerts()
    {
        if (_loading)
        {
            return;
        }

        try
        {
            _settings.Save(_settings.Current with
            {
                Memory = MemoryAlert.IsChecked == true,
                Growth = GrowthAlert.IsChecked == true,
                LowDiskSpace = LowDiskAlert.IsChecked == true,
                Threshold = (int)Math.Round(Threshold.Value)
            });
            AlertStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AlertStatus.Text = $"Couldn't save. {ex.Message}";
            AlertStatus.Visibility = Visibility.Visible;
        }
    }

    private void TestClick(object sender, RoutedEventArgs e)
    {
        AlertStatus.Text = _alerts.Test()
            ? "Test notification sent. It should appear in the corner of your screen."
            : "Windows is holding notifications right now (Focus or Do Not Disturb). Try again later.";
        AlertStatus.Visibility = Visibility.Visible;
    }

    private void LaunchChanged(object sender, RoutedEventArgs e)
    {
        bool enable = LaunchAtSignIn.IsChecked == true;
        try
        {
            Services.LaunchAtSignIn.Set(enable);
            LaunchStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            LaunchAtSignIn.IsChecked = !enable;
            ShowLaunchStatus($"Couldn't change startup. {ex.Message}");
        }
    }

    private void ShowLaunchStatus(string message)
    {
        LaunchStatus.Text = message;
        LaunchStatus.Visibility = Visibility.Visible;
    }

    private void OpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        OpenFolder(_dataFolder);
    }

    private void OpenLogsFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenFolder(_logsFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            LogsStatus.Text = $"Couldn't open the logs folder. {exception.Message}";
            return;
        }

        LogsStatus.Text = "Opened the logs folder.";
    }

    private void CopyLogsPathClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(_logsFolder);
            LogsStatus.Text = "Path copied.";
        }
        catch (ExternalException)
        {
            LogsStatus.Text = "The clipboard is busy. Try again.";
        }
    }

    private void SendToAgentClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } owner)
        {
            _analysis.Show(owner);
        }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        using Process? explorer = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private static string Days(int days) => days == 1
        ? "1 day"
        : string.Create(CultureInfo.CurrentCulture, $"{days} days");
}
