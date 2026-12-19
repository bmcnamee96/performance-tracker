using System.ComponentModel;
using System.Globalization;
using System.Windows;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Desktop.Services;
using PerformanceTracker.Infrastructure.Logging;

namespace PerformanceTracker.Desktop;

/// <summary>Lets the user choose what to analyze and starts the thread on Send.</summary>
public partial class AgentAnalysisDialog : Window
{
    private readonly AgentAnalysisDialogService _analysis;
    private readonly PerformanceEvent? _slowdown;
    private bool _busy;
    private bool _started;

    internal AgentAnalysisDialog(AgentAnalysisDialogService analysis, PerformanceEvent? slowdown)
    {
        InitializeComponent();
        _analysis = analysis;
        _slowdown = slowdown;
        Agent.ItemsSource = analysis.Agents;
        Agent.SelectedItem = analysis.Agents.FirstOrDefault(choice => choice.Name == analysis.LastAgentName) ?? analysis.Agents[0];
        List<RangeChoice> ranges =
        [
            new("Last hour", TimeSpan.FromHours(1)),
            new("Last 24 hours", TimeSpan.FromDays(1)),
            new("Last 7 days", TimeSpan.FromDays(7))
        ];
        if (slowdown is not null)
        {
            ranges.Insert(0, new("Around this slowdown", null));
            Question.Text = $"What caused the slowdown “{slowdown.Summary}” at {FormatLocal(slowdown.StartedAtUtc)}, and what can I do about it?";
            EventRange.Text = $"{FormatLocal(slowdown.StartedAtUtc.AddMinutes(-15))} to {FormatLocal(slowdown.EndedAtUtc.AddMinutes(15))}";
            Range.SelectionChanged += (_, _) => EventRange.Visibility =
                Range.SelectedItem is RangeChoice { Length: null } ? Visibility.Visible : Visibility.Collapsed;
        }

        Range.ItemsSource = ranges;
        Range.SelectedIndex = 0;
        Loaded += (_, _) => Agent.Focus();
    }

    private async void SendClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _started || Agent.SelectedItem is not AgentChoice agent || Range.SelectedItem is not RangeChoice range)
        {
            return;
        }

        string title = _slowdown is null ? "Performance Tracker log analysis" : "Performance Tracker slowdown analysis";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset start = range.Length is { } length ? now - length : _slowdown!.StartedAtUtc.AddMinutes(-15);
        DateTimeOffset end = range.Length is not null ? now : _slowdown!.EndedAtUtc.AddMinutes(15);
        SetBusy(true);
        ShowStatus("Starting a thread in T3 Code…");
        try
        {
            T3LaunchResult result = await _analysis.SendAsync(agent, title, start, end, Question.Text);
            if (result.Succeeded)
            {
                _started = true;
                ShowStatus($"Started in T3 Code\n{title}");
                SendButton.Visibility = Visibility.Collapsed;
                OpenButton.Visibility = Visibility.Visible;
                CancelButton.Content = "Close";
            }
            else
            {
                ShowStatus(result.Error ?? "Couldn't start a thread in T3 Code.");
            }
        }
        finally
        {
            SetBusy(false);
        }

        if (_started)
        {
            OpenButton.Focus();
        }
    }

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        T3LaunchResult result;
        SetBusy(true);
        try
        {
            result = await _analysis.OpenAppAsync();
        }
        finally
        {
            SetBusy(false);
        }

        if (result.Succeeded)
        {
            Close();
        }
        else
        {
            ShowStatus($"The thread started, but T3 Code couldn't open.\n{result.Error}");
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Form.IsEnabled = !busy && !_started;
        SendButton.IsEnabled = !busy && !_started;
        OpenButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowStatus(string text)
    {
        StatusArea.Visibility = Visibility.Visible;
        Status.Text = text;
    }

    private void WindowClosing(object? sender, CancelEventArgs e) => e.Cancel = _busy;

    private static string FormatLocal(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("MMM d, yyyy h:mm tt zzz", CultureInfo.CurrentCulture);

    private sealed record RangeChoice(string Label, TimeSpan? Length);
}
