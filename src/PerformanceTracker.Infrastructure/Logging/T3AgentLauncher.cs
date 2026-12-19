using System.ComponentModel;
using System.Text.Json;
using PerformanceTracker.Core.Configuration;

namespace PerformanceTracker.Infrastructure.Logging;

public sealed record T3LaunchResult(bool Succeeded, string? ThreadId = null, string? Error = null);

/// <summary>Starts a T3 Code analysis thread or opens the desktop app.</summary>
public sealed class T3AgentLauncher(AgentLogSettings settings, IT3ProcessRunner processRunner)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public Task<T3LaunchResult> StartThreadAsync(string title, T3AgentSettings? agent, string prompt) =>
        agent is { } && (string.IsNullOrWhiteSpace(agent.Provider) || string.IsNullOrWhiteSpace(agent.Model))
            ? Task.FromResult(new T3LaunchResult(false, Error: $"Set both Provider and Model for the agent “{agent.Name}”."))
            : Task.Run(() => RunAsync(BuildThreadArguments(settings.T3Project, title, agent), prompt));

    public Task<T3LaunchResult> OpenAppAsync() =>
        Task.Run(() => RunAsync(["app"], null));

    internal static string[] BuildThreadArguments(string project, string title, T3AgentSettings? agent)
    {
        List<string> arguments = ["thread", "start", "--json", "--title", title];
        if (agent is not null)
        {
            arguments.AddRange(["--provider", agent.Provider, "--model", agent.Model]);
            foreach ((string key, string value) in agent.Options)
            {
                arguments.AddRange(["--option", $"{key}={value}"]);
            }
        }

        arguments.AddRange([project, "-"]);
        return arguments.ToArray();
    }

    internal static string ResolveCliPath(string? configuredPath, string? environmentPath, string userProfile)
    {
        string path = !string.IsNullOrWhiteSpace(configuredPath) ? configuredPath
            : !string.IsNullOrWhiteSpace(environmentPath) ? environmentPath
            : Path.Combine(userProfile, ".t3", "bin", "t3.cmd");
        path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        return File.Exists(path) ? path
            : throw new FileNotFoundException($"Couldn't find the T3 Code CLI at {path}. Open T3 Code to set up its CLI, or set AgentLog.T3CliPath or T3CODE_CLI_PATH.");
    }

    internal static string ParseThreadId(string output)
    {
        string trimmed = output.Trim();
        try
        {
            using JsonDocument json = JsonDocument.Parse(trimmed);
            return FindThreadId(json.RootElement, "threadId") ?? FindThreadId(json.RootElement, "id") ?? trimmed;
        }
        catch (JsonException)
        {
            return trimmed;
        }
    }

    private static string? FindThreadId(JsonElement element, string field)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(field, out JsonElement id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() is { Length: > 0 } value)
            {
                return value;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (FindThreadId(property.Value, field) is { } nestedId)
                {
                    return nestedId;
                }
            }
        }

        return null;
    }

    private async Task<T3LaunchResult> RunAsync(string[] arguments, string? prompt)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(settings.T3Project))
            {
                return new(false, Error: "Set AgentLog.T3Project to a project path or ID in T3 Code.");
            }

            string cli = ResolveCliPath(settings.T3CliPath, Environment.GetEnvironmentVariable("T3CODE_CLI_PATH"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            string? workingDirectory = Path.IsPathFullyQualified(settings.T3Project) && Directory.Exists(settings.T3Project)
                ? settings.T3Project : null;
            using CancellationTokenSource timeout = new(Timeout);
            T3ProcessResult result = await processRunner.RunAsync(cli, arguments, workingDirectory, prompt, timeout.Token)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                string details = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
                return new(false, Error: $"T3 Code exited with code {result.ExitCode}.\n{details.Trim()}".TrimEnd());
            }

            return new(true, prompt is null ? null : ParseThreadId(result.StandardOutput));
        }
        catch (OperationCanceledException)
        {
            string retry = prompt is null ? "Try opening T3 Code again." : "Check T3 Code for the thread before trying again.";
            return new(false, Error: $"T3 Code didn't respond within 60 seconds. {retry}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return new(false, Error: exception.Message);
        }
    }
}
