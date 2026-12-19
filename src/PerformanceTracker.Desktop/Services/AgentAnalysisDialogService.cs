using System.IO;
using System.Security;
using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Infrastructure.Logging;
using PerformanceTracker.Infrastructure.Storage;

namespace PerformanceTracker.Desktop.Services;

internal sealed record AgentChoice(string Name, T3AgentSettings? Settings);

/// <summary>Shares the analysis dialog and its launch settings between Settings and the Event Timeline.</summary>
public sealed partial class AgentAnalysisDialogService(
    IOptions<AgentLogSettings> options,
    UserSettingsStore userSettings,
    SqliteSampleRepository repository,
    AgentLogWriter agentLog,
    T3AgentLauncher launcher,
    ILogger<AgentAnalysisDialogService> logger)
{
    internal IReadOnlyList<AgentChoice> Agents { get; } =
        [new("Project default", null), .. options.Value.T3Agents.Select(agent => new AgentChoice(agent.Name, agent))];

    internal string? LastAgentName => userSettings.Current.LastAnalysisAgent;

    public void Show(Window owner, PerformanceEvent? slowdown = null) =>
        new AgentAnalysisDialog(this, slowdown) { Owner = owner }.ShowDialog();

    internal async Task<T3LaunchResult> SendAsync(AgentChoice agent, string title, DateTimeOffset start, DateTimeOffset end, string question)
    {
        string prompt = AgentAnalysisPrompt.Build(agentLog.DirectoryPath, repository.DatabasePath, start, end, TimeZoneInfo.Local, question);
        T3LaunchResult result = await launcher.StartThreadAsync(title, agent.Settings, prompt);
        if (result.Succeeded && LastAgentName != agent.Name)
        {
            try
            {
                userSettings.Save(userSettings.Current with { LastAnalysisAgent = agent.Name });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                LogRememberAgentFailed(logger, exception);
            }
        }

        return result;
    }

    internal Task<T3LaunchResult> OpenAppAsync() => launcher.OpenAppAsync();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't remember the last analysis agent.")]
    private static partial void LogRememberAgentFailed(ILogger logger, Exception exception);
}
