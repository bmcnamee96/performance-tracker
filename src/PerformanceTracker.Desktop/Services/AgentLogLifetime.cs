using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Infrastructure.Logging;
using PerformanceTracker.Infrastructure.Services;

namespace PerformanceTracker.Desktop.Services;

/// <summary>Writes the session markers and drains the export when the desktop app exits.</summary>
internal sealed class AgentLogLifetime(
    AgentLogWriter writer,
    IOptions<CollectorSettings> collector,
    IOptions<RetentionSettings> retention,
    IOptions<AgentLogSettings> agentLog) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (writer.Enabled)
        {
            Assembly assembly = typeof(App).Assembly;
            writer.Write(new SessionLogRecord("start")
            {
                AppVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? assembly.GetName().Version?.ToString(),
                OsVersion = Environment.OSVersion.VersionString,
                LogicalCpuCount = Environment.ProcessorCount,
                TotalRamMb = WindowsPerformanceCollector.GetTotalPhysicalMemoryMb(),
                SampleIntervalSeconds = Math.Max(1, collector.Value.SampleIntervalSeconds),
                Collector = collector.Value,
                Retention = AgentLogRetention.FromSettings(retention.Value, agentLog.Value),
                IncludeMinuteRollups = writer.IncludeMinuteRollups
            });
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            writer.Write(new SessionLogRecord("stop"));
        }

        return writer.CompleteAsync(cancellationToken);
    }
}
