using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Core.Services;

/// <summary>
/// The detector reports a fresh event every sample while a slowdown lasts, and under heavy load the reported
/// kind flips back and forth (memory, download, memory...). This folds overlapping reports into one entry per
/// slowdown so the history reads "Memory full · 12 min" instead of dozens of near-identical rows.
/// </summary>
public static class EventMerging
{
    /// <summary>Largest gap between two reports that still counts as the same slowdown.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How close a saved slowdown's latest reading must be to a new detection of the same kind for the detection to
    /// extend that row instead of saving a duplicate. One sample interval: copies sampling the same machine are
    /// less than one interval apart.
    /// </summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(5);

    /// <summary>Returns the combined event when <paramref name="next"/> continues <paramref name="previous"/>, otherwise null.</summary>
    public static PerformanceEvent? TryMerge(PerformanceEvent previous, PerformanceEvent next)
    {
        bool continues = next.StartedAtUtc <= previous.EndedAtUtc + MaxGap && next.EndedAtUtc >= previous.EndedAtUtc;
        return continues ? Combine(previous, next) : null;
    }

    /// <summary>
    /// Returns the combined event when <paramref name="next"/> belongs to the episode that is still open (inside the
    /// cooldown), otherwise null. A detection of the same kind always extends the open episode; another kind only
    /// joins it when it continues within <see cref="MaxGap"/>.
    /// </summary>
    public static PerformanceEvent? TryExtendOpen(PerformanceEvent open, PerformanceEvent next) =>
        TryMerge(open, next) ?? (IsSameKind(open, next) ? Combine(open, next) : null);

    /// <summary>Whether two reports describe the same kind of slowdown.</summary>
    public static bool IsSameKind(PerformanceEvent first, PerformanceEvent second) =>
        string.Equals(first.Summary, second.Summary, StringComparison.Ordinal);

    /// <summary>
    /// Folds <paramref name="next"/> into <paramref name="previous"/>: the bounds cover both, severity only goes up,
    /// and the latest reading supplies the end and trigger sample.
    /// </summary>
    public static PerformanceEvent Combine(PerformanceEvent previous, PerformanceEvent next)
    {
        // The title only changes when things get worse, so the entry doesn't flicker between kinds.
        bool worse = next.Severity > previous.Severity;
        PerformanceEvent latest = next.EndedAtUtc >= previous.EndedAtUtc ? next : previous;
        return next with
        {
            StartedAtUtc = previous.StartedAtUtc < next.StartedAtUtc ? previous.StartedAtUtc : next.StartedAtUtc,
            EndedAtUtc = latest.EndedAtUtc,
            TriggerSample = latest.TriggerSample,
            Severity = worse ? next.Severity : previous.Severity,
            Summary = worse ? next.Summary : previous.Summary,
            // Keep a named culprit once one has been found; the generic text is less useful.
            LikelyCause = NamesAnApp(next.LikelyCause) || !NamesAnApp(previous.LikelyCause) ? next.LikelyCause : previous.LikelyCause,
            ForegroundApp = next.ForegroundApp ?? previous.ForegroundApp
        };
    }

    /// <summary>How long the slowdown lasted, in plain words ("under a minute", "3 min", "1 h 5 min").</summary>
    public static string DescribeDuration(PerformanceEvent performanceEvent)
    {
        TimeSpan length = performanceEvent.EndedAtUtc - performanceEvent.StartedAtUtc;
        return length switch
        {
            { TotalMinutes: < 1 } => "under a minute",
            { TotalHours: < 1 } => $"{(int)Math.Round(length.TotalMinutes)} min",
            _ => length.Minutes == 0 ? $"{(int)length.TotalHours} h" : $"{(int)length.TotalHours} h {length.Minutes} min"
        };
    }

    private static bool NamesAnApp(string cause) =>
        cause.Contains("jumped to", StringComparison.Ordinal) ||
        cause.Contains("grew by", StringComparison.Ordinal) ||
        cause.Contains("Biggest app:", StringComparison.Ordinal);
}
