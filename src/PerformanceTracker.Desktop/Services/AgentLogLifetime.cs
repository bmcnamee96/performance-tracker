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
    private static readonly TimeSpan FinalDrainWait = TimeSpan.FromSeconds(1);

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

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Monitoring stops first (it is registered after this service), so any slowdown end record is already
        // queued. Write the stop marker even when the shutdown budget is spent; queuing it never blocks.
        writer.Write(new SessionLogRecord("stop"));
        Task drained = writer.CompleteAsync(CancellationToken.None);
        try
        {
            await drained.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Out of budget: give the queued end and stop records a last moment to reach disk.
            await Task.WhenAny(drained, Task.Delay(FinalDrainWait, CancellationToken.None)).ConfigureAwait(false);
        }
    }
}
