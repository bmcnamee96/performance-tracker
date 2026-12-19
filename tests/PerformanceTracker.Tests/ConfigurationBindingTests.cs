using System.Text;
using Microsoft.Extensions.Configuration;
using PerformanceTracker.Core.Configuration;
using Xunit;

namespace PerformanceTracker.Tests;

public sealed class ConfigurationBindingTests
{
    [Fact]
    public void BindsTheShippedAnalysisAgentsOnce()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("tracker-appsettings.json")
            .Build();

        AgentLogSettings settings = configuration.GetSection("AgentLog").Get<AgentLogSettings>()!;

        Assert.Null(settings.T3CliPath);
        Assert.Equal(@"C:\Dev\performance-tracker", settings.T3Project);
        Assert.Collection(settings.T3Agents,
            opus =>
            {
                Assert.Equal("Claude Opus 5.5", opus.Name);
                Assert.Equal("claudeAgent", opus.Provider);
                Assert.Equal("claude-opus-5-5", opus.Model);
                Assert.Equal("high", Assert.Single(opus.Options).Value);
                Assert.True(opus.Options.ContainsKey("effort"));
            },
            sonnet =>
            {
                Assert.Equal("Claude Sonnet 5.5", sonnet.Name);
                Assert.Equal("claudeAgent", sonnet.Provider);
                Assert.Equal("claude-sonnet-5-5", sonnet.Model);
                Assert.Empty(sonnet.Options);
            },
            codex =>
            {
                Assert.Equal("Codex Sol", codex.Name);
                Assert.Equal("codex", codex.Provider);
                Assert.Equal("gpt-6.2-sol", codex.Model);
                Assert.Equal("high", Assert.Single(codex.Options).Value);
                Assert.True(codex.Options.ContainsKey("reasoningEffort"));
            });
    }

    [Fact]
    public void BindsCollectorAndRetentionSettings()
    {
        const string json =
            """
            {
              "Collector": {
                "SampleIntervalSeconds": 3,
                "EnableExtendedWindowsMetrics": true,
                "EnableGamingTelemetry": true,
                "CapturePerProcessGpuMetrics": true,
                "CaptureNetworkLatencyMetrics": true,
                "CpuHighPercent": 88,
                "CpuHighDurationSeconds": 12,
                "MemoryHighPercent": 91,
                "DiskActiveHighPercent": 93,
                "DiskQueueHighThreshold": 3.5,
                "DiskResponseHighMs": 30,
                "GpuHighPercent": 97,
                "GpuMemoryHighPercent": 92,
                "NetworkLatencyHighMs": 125,
                "FpsLowThreshold": 55,
                "FrameTimeHighMs": 22,
                "FrameTimeP95HighMs": 35,
                "InputLatencyHighMs": 45,
                "RenderLatencyHighMs": 28,
                "EventCooldownSeconds": 45,
                "EventContextWindowSeconds": 60,
                "TopProcessLimit": 7
              },
              "Retention": {
                "RawSampleRetentionHours": 48,
                "EventRetentionDays": 30,
                "DailySummaryRetentionDays": 180
              }
            }
            """;

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        IConfiguration configuration = new ConfigurationBuilder()
            .AddJsonStream(stream)
            .Build();

        CollectorSettings collector = configuration.GetSection("Collector").Get<CollectorSettings>()!;
        RetentionSettings retention = configuration.GetSection("Retention").Get<RetentionSettings>()!;

        Assert.Equal(3, collector.SampleIntervalSeconds);
        Assert.True(collector.EnableExtendedWindowsMetrics);
        Assert.True(collector.EnableGamingTelemetry);
        Assert.True(collector.CapturePerProcessGpuMetrics);
        Assert.True(collector.CaptureNetworkLatencyMetrics);
        Assert.Equal(88, collector.CpuHighPercent);
        Assert.Equal(3.5, collector.DiskQueueHighThreshold);
        Assert.Equal(97, collector.GpuHighPercent);
        Assert.Equal(55, collector.FpsLowThreshold);
        Assert.Equal(7, collector.TopProcessLimit);
        Assert.Equal(48, retention.RawSampleRetentionHours);
        Assert.Equal(30, retention.EventRetentionDays);
        Assert.Equal(180, retention.DailySummaryRetentionDays);
    }
}
