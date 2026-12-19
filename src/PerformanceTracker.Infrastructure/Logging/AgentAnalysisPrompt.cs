using System.Globalization;

namespace PerformanceTracker.Infrastructure.Logging;

/// <summary>Builds the read-only analysis request sent to the selected agent.</summary>
public static class AgentAnalysisPrompt
{
    public const string DefaultQuestion = "Find what caused slowdowns in this period and what I can do about it";

    public static string Build(
        string logsFolder, string databasePath, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone, string? question)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);

        string fullDatabasePath = Path.GetFullPath(databasePath);
        string databaseUri = new Uri(fullDatabasePath).AbsoluteUri + "?mode=ro";
        DateTimeOffset localStart = TimeZoneInfo.ConvertTime(start, zone);
        DateTimeOffset localEnd = TimeZoneInfo.ConvertTime(end, zone);
        DateOnly firstDay = DateOnly.FromDateTime(localStart.Date);
        DateOnly lastDay = DateOnly.FromDateTime(localEnd.Date);
        string files = string.Join("\n", Enumerable.Range(firstDay.DayNumber, lastDay.DayNumber - firstDay.DayNumber + 1)
            .Select(day => "- " + AgentLogWriter.GetFileName(DateOnly.FromDayNumber(day))));

        return string.Create(CultureInfo.InvariantCulture, $"""
            Analyze the Performance Tracker logs for this time range.

            Logs folder: {logsFolder}
            Read this first for the schema and analysis recipes: {Path.Combine(logsFolder, "README.md")}
            SQLite database: {fullDatabasePath}

            Start: {localStart:O} (local) / {start.UtcDateTime:O} (UTC)
            End:   {localEnd:O} (local) / {end.UtcDateTime:O} (UTC)
            Daily JSONL files for these local dates (some may be missing):
            {files}
            Filter records by their UTC measurement or event timestamps. Include slowdown episodes that overlap the range.

            Question:
            {(string.IsNullOrWhiteSpace(question) ? DefaultQuestion : question.Trim())}

            Work read-only. Do not modify or delete the logs or database. If you need SQLite, enable URI handling and open this file URI in read-only mode: {databaseUri}
            Ask before killing processes or changing system settings.
            If code-level fixes are relevant, inspect the app source in the project working directory and recommend changes.
            Finish with a plain-language summary of the top causes ranked, the evidence (timestamps and numbers), and concrete recommendations.
            """);
    }
}
