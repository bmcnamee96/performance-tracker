namespace PerformanceTracker.Core.Configuration;

public sealed class AgentLogSettings
{
    public bool Enabled { get; set; } = true;

    public int RetentionDays { get; set; } = 30;

    public bool IncludeMinuteRollups { get; set; } = true;
    public string? T3CliPath { get; set; }
    public string T3Project { get; set; } = @"C:\Dev\performance-tracker";
    public List<T3AgentSettings> T3Agents { get; set; } = [];
}

public sealed class T3AgentSettings
{
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public Dictionary<string, string> Options { get; set; } = [];
}
