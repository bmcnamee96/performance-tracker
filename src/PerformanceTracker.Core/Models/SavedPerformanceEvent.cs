namespace PerformanceTracker.Core.Models;

/// <summary>A slowdown as saved: its row id, its bounds after saving, and whether the row was newly inserted.</summary>
public sealed record SavedPerformanceEvent(long Id, PerformanceEvent Event, bool IsNew);
