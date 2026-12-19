using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Infrastructure.Logging;
using Xunit;

namespace PerformanceTracker.Tests;

public sealed class AgentAnalysisTests
{
    [Fact]
    public void BuildsArgumentsForProjectDefault()
    {
        const string project = @"C:\Dev\Performance Tracker";
        string[] arguments = T3AgentLauncher.BuildThreadArguments(project, "Log analysis", null);

        Assert.Equal(new[] { "thread", "start", "--json", "--title", "Log analysis", project, "-" }, arguments);
    }

    [Fact]
    public void BuildsArgumentsWithProviderModelAndRepeatedOptions()
    {
        T3AgentSettings agent = new()
        {
            Provider = "codex",
            Model = "gpt-6.2-sol",
            Options = new() { ["reasoningEffort"] = "high", ["example"] = "two words" }
        };
        const string project = @"C:\Dev\Performance Tracker";
        string[] arguments = T3AgentLauncher.BuildThreadArguments(project, "Log analysis", agent);
        string[] expected =
        [
            "thread", "start", "--json", "--title", "Log analysis", "--provider", "codex", "--model", "gpt-6.2-sol",
            "--option", "reasoningEffort=high", "--option", "example=two words", project, "-"
        ];

        Assert.Equal(expected, arguments);
        Assert.Equal(expected, T3ProcessRunner.CreateStartInfo(@"C:\Program Files\T3\t3.exe", arguments, null).ArgumentList);
    }

    [Fact]
    public async Task CommandShimPreservesSpacesShellCharactersAndMultilineUtf8Input()
    {
        using TestFolder folder = new();
        string cli = folder.CreateFile("a fake shim.cmd",
            """
            @echo off
            echo %1
            powershell.exe -NoProfile -NonInteractive -Command "[Console]::InputEncoding = [Text.Encoding]::UTF8; [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); [Console]::Write([Console]::In.ReadToEnd())"
            """);
        const string project = @"C:\Dev\A & B %PATH% !";
        const string prompt = "First line\nRésumé of the slowdown";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));

        T3ProcessResult result = await new T3ProcessRunner().RunAsync(cli, [project], null, prompt, timeout.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        Assert.Equal($"\"{project}\"\n{prompt}", result.StandardOutput.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void ResolvesCliFromConfigurationThenEnvironmentThenDefault()
    {
        using TestFolder folder = new();
        string configured = folder.CreateFile("custom cmd.cmd", "");
        string environment = folder.CreateFile("env.cmd", "");
        string defaultPath = folder.CreateFile(@".t3\bin\t3.cmd", "");

        Assert.Equal(configured, T3AgentLauncher.ResolveCliPath(configured, environment, folder.Path));
        Assert.Equal(environment, T3AgentLauncher.ResolveCliPath(null, environment, folder.Path));
        Assert.Equal(defaultPath, T3AgentLauncher.ResolveCliPath(null, null, folder.Path));

        string missing = Path.Combine(folder.Path, "missing.cmd");
        FileNotFoundException error = Assert.Throws<FileNotFoundException>(
            () => T3AgentLauncher.ResolveCliPath(missing, environment, folder.Path));
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"id":"thread-1"}""", "thread-1")]
    [InlineData("""{"id":"project-1","thread":{"threadId":"thread-2"}}""", "thread-2")]
    [InlineData("""{"thread":{"id":"thread-3"}}""", "thread-3")]
    [InlineData("""{"unexpected":true}""", """{"unexpected":true}""")]
    [InlineData("  raw output\r\n", "raw output")]
    public void ParsesThreadIdOrKeepsRawOutput(string output, string expected) =>
        Assert.Equal(expected, T3AgentLauncher.ParseThreadId(output));

    [Fact]
    public async Task LaunchesThroughProcessRunnerAndReportsExitErrors()
    {
        using TestFolder folder = new();
        string cli = folder.CreateFile("t3.cmd", "");
        StubRunner runner = new();
        T3AgentLauncher launcher = new(new AgentLogSettings { T3CliPath = cli, T3Project = folder.Path }, runner);

        T3LaunchResult success = await launcher.StartThreadAsync("Log analysis", null, "First line\nSecond line");

        Assert.True(success.Succeeded);
        Assert.Equal("example-thread", success.ThreadId);
        Assert.Equal(cli, runner.CliPath);
        Assert.Equal(folder.Path, runner.WorkingDirectory);
        Assert.Equal("First line\nSecond line", runner.Input);
        Assert.Equal("-", runner.Arguments[^1]);

        runner.Result = new(1, "", "Project could not be found.");
        T3LaunchResult failure = await launcher.OpenAppAsync();

        Assert.False(failure.Succeeded);
        Assert.Contains("Project could not be found.", failure.Error, StringComparison.Ordinal);
        Assert.Equal(["app"], runner.Arguments);
        Assert.Null(runner.Input);
    }

    [Fact]
    public void PromptIncludesLocalAndUtcTimesAndFilesAcrossLocalMidnight()
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        DateTimeOffset start = new(2026, 10, 31, 23, 30, 0, TimeSpan.FromHours(-4));
        DateTimeOffset end = new(2026, 11, 1, 2, 30, 0, TimeSpan.FromHours(-5));
        const string database = @"C:\Tracker Data\tracker #1.db";
        const string logs = @"C:\Tracker Data\logs";

        string prompt = AgentAnalysisPrompt.Build(logs, database, start, end, zone, "Why did the editor stutter?\nCompare CPU and disk.");

        Assert.Contains(logs, prompt, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(logs, "README.md"), prompt, StringComparison.Ordinal);
        Assert.Contains(database, prompt, StringComparison.Ordinal);
        Assert.Contains("file:///C:/Tracker%20Data/tracker%20%231.db?mode=ro", prompt, StringComparison.Ordinal);
        Assert.Contains("2026-10-31T23:30:00.0000000-04:00 (local) / 2026-11-01T03:30:00.0000000Z (UTC)", prompt, StringComparison.Ordinal);
        Assert.Contains("2026-11-01T02:30:00.0000000-05:00 (local) / 2026-11-01T07:30:00.0000000Z (UTC)", prompt, StringComparison.Ordinal);
        Assert.Contains("- perf-2026-10-31.jsonl\n- perf-2026-11-01.jsonl", prompt.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("perf-2026-11-02.jsonl", prompt, StringComparison.Ordinal);
        Assert.Contains("Why did the editor stutter?\nCompare CPU and disk.", prompt, StringComparison.Ordinal);
        Assert.Contains("Do not modify or delete the logs or database", prompt, StringComparison.Ordinal);
        Assert.Contains("Ask before killing processes or changing system settings", prompt, StringComparison.Ordinal);
        Assert.Contains("app source in the project working directory", prompt, StringComparison.Ordinal);
        Assert.Contains("top causes ranked, the evidence (timestamps and numbers), and concrete recommendations", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" \n ")]
    public void PromptUsesDefaultQuestionWhenBlank(string? question)
    {
        string prompt = AgentAnalysisPrompt.Build(@"C:\Tracker\logs", @"C:\Tracker\data.db",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1), TimeZoneInfo.Utc, question);

        Assert.Contains(AgentAnalysisPrompt.DefaultQuestion, prompt, StringComparison.Ordinal);
        Assert.Contains("perf-1970-01-01.jsonl", prompt, StringComparison.Ordinal);
    }

    private sealed class StubRunner : IT3ProcessRunner
    {
        public T3ProcessResult Result { get; set; } = new(0, """{"threadId":"example-thread"}""", "");
        public string? CliPath { get; private set; }
        public string? WorkingDirectory { get; private set; }
        public string? Input { get; private set; }
        public IReadOnlyList<string> Arguments { get; private set; } = [];

        public Task<T3ProcessResult> RunAsync(string cliPath, IReadOnlyList<string> arguments, string? workingDirectory,
            string? standardInput, CancellationToken cancellationToken)
        {
            CliPath = cliPath;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
            Input = standardInput;
            return Task.FromResult(Result);
        }
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("t3 agent tests ").FullName;

        public string CreateFile(string name, string content)
        {
            string file = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
            return file;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
