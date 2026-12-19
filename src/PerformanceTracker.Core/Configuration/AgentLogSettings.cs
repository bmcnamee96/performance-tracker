namespace PerformanceTracker.Core.Configuration;

public sealed class AgentLogSettings
{
    public bool Enabled { get; set; } = true;

    public int RetentionDays { get; set; } = 30;

    public bool IncludeMinuteRollups { get; set; } = true;
}
