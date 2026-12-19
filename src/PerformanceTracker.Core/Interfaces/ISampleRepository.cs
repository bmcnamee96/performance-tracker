using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Core.Interfaces;

public interface ISampleRepository
{
    Task EnsureCreatedAsync(CancellationToken cancellationToken);

    Task SaveMetricSampleAsync(MetricSample sample, CancellationToken cancellationToken);

    /// <summary>Saves a new slowdown and returns its id, so it can be extended while it lasts.</summary>
    Task<long> SavePerformanceEventAsync(PerformanceEvent performanceEvent, CancellationToken cancellationToken);

    /// <summary>Updates a saved slowdown as it continues (end time, severity, title, cause).</summary>
    Task UpdatePerformanceEventAsync(long id, PerformanceEvent performanceEvent, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a new slowdown unless a saved one with the same summary overlaps it and was last extended within
    /// <paramref name="window"/> of its latest reading. That row is extended instead, so two writers can't save the
    /// same slowdown twice. The default implementation always inserts.
    /// </summary>
    async Task<SavedPerformanceEvent> SaveOrExtendPerformanceEventAsync(
        PerformanceEvent performanceEvent,
        TimeSpan window,
        CancellationToken cancellationToken) =>
        new(await SavePerformanceEventAsync(performanceEvent, cancellationToken).ConfigureAwait(false), performanceEvent, IsNew: true);
}
