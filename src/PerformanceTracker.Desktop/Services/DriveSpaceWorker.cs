using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Infrastructure.Services;
using PerformanceTracker.Infrastructure.Storage;

namespace PerformanceTracker.Desktop.Services;

/// <summary>Records how full each drive is every few minutes, so the Storage tab can show how fast space is used up.</summary>
public sealed partial class DriveSpaceWorker(
    SqliteSampleRepository repository,
    IOptions<RetentionSettings> retention,
    ILogger<DriveSpaceWorker> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>Raised on a background thread after each reading is stored.</summary>
    public event EventHandler<IReadOnlyList<DriveSpaceSample>>? Sampled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRunDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    IReadOnlyList<DriveSpaceSample> samples = await Task.Run(() =>
                    {
                        IReadOnlyList<DriveSpaceSample> drives = StorageScanner.ReadDrives(now);
                        repository.SaveDriveSpaceSamples(drives, now.AddDays(-Math.Max(1, retention.Value.DriveSpaceRetentionDays)));
                        return drives;
                    }, stoppingToken);
                    Sampled?.Invoke(this, samples);
                }
                catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
                {
                    LogSampleFailed(logger, exception);
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    [LoggerMessage(EventId = 1200, Level = LogLevel.Warning, Message = "Couldn't record drive space; it will retry later.")]
    private static partial void LogSampleFailed(ILogger logger, Exception exception);
}
