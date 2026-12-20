namespace PerformanceTracker.Infrastructure.Logging;

internal static class AgentLogReadme
{
    public static string Build(string databasePath, AgentLogRetention retention) => $$"""
        # Performance Tracker logs

        > **Start here.** If you are an AI agent investigating a slowdown, read this guide, then inspect the daily
        > JSONL files for the affected time and use SQLite for detailed readings or longer history.

        `perf-YYYY-MM-DD.jsonl` is an append-only file named for the local date of each record's `ts`.
        Each line is one UTF-8 JSON object. The app flushes each batch so you can read the file while it is running.
        Writes are best effort during disk errors or a full queue. An interrupted write can leave an incomplete line.
        Available fields vary by collector and hardware. Null fields are omitted. An absent reading is not zero.

        Every record has `ts` (ISO-8601 UTC time when the record was created), `type` (see below), and `schema` (currently 1).

        ## `session`

        `event` is `start` or `stop`. Only one tracker runs per database at a time, so sessions don't overlap.
        A `stop` is written on every orderly exit, after the end record of any slowdown still open. A `start`
        without a `stop` means the app exited abruptly (crash, forced kill, or power loss). Start records also have:

        - `appVersion` and `osVersion` are version strings.
        - `logicalCpuCount` is the number of logical CPUs available to the app. `totalRamMb` is physical RAM in MiB.
        - `sampleIntervalSeconds` is the effective sample interval in seconds.
        - `includeMinuteRollups` is whether minute exports are enabled.
        - `collector` contains the collector configuration after loading overrides. `sampleIntervalSeconds` and
          `eventContextWindowSeconds` are configured durations in seconds, with effective minimums of 1 and 5.
          `eventCooldownSeconds` is the allowed gap without a detection in seconds, with an effective minimum of 0.
          `cpuHighDurationSeconds` is a duration in seconds. `topProcessLimit` is a process count.
        - Collector percentage thresholds are `cpuHighPercent`, `memoryHighPercent`, `diskActiveHighPercent`,
          `gpuHighPercent`, and `gpuMemoryHighPercent`. `diskQueueHighThreshold` is an I/O request count.
        - Collector latency thresholds are `diskResponseHighMs`, `networkLatencyHighMs`, `frameTimeHighMs`,
          `frameTimeP95HighMs`, `inputLatencyHighMs`, and `renderLatencyHighMs`, all in milliseconds.
          `fpsLowThreshold` is in frames per second.
        - Collector switches are `enableExtendedWindowsMetrics`, `enableGamingTelemetry`,
          `capturePerProcessGpuMetrics`, and `captureNetworkLatencyMetrics`.
        - `retention` contains the effective limits from the table below.

        ## `minute`

        `minuteStartedAtUtc` is the start of the UTC clock minute. `sampleCount` counts all readings in that bucket.
        The first and final buckets may be partial. Minutes without readings have no record. Each metric below
        is an object with `avg` and `max` computed from the available readings for that metric.

        | Fields | Units |
        | --- | --- |
        | `cpuUsagePercent`, `memoryUsedPercent`, `commitUsedPercent`, `diskActiveTimePercent`, `gpuUsagePercent`, `gpuMemoryUsedPercent` | Percent |
        | `diskQueueLength` | I/O requests |
        | `diskAverageResponseMs` | Milliseconds |
        | `networkReceiveKbps`, `networkSendKbps` | 1,024 bits per second |

        `minAvailableMemoryMb` is the lowest available RAM reading in MiB. `foregroundApp` is the most frequently
        sampled foreground process name, with ties going to the first one observed. `topProcessName` and
        `topProcessMemoryMb` give the largest-memory process in the final sample and its memory in MiB.

        ## `slowdown`

        `phase` is `start` when an episode is first saved or `end` when it closes, either after `eventCooldownSeconds`
        without a detection or when the app exits. Match phases by `eventId`, the SQLite `performance_events.id`.
        `severity` is `Info`, `Warning`, or `Critical`. `summary` and `likelyCause` describe the detection and its
        suspected cause. `foregroundApp` is the foreground process name when known.
        `startedAtUtc` and `endedAtUtc` are the episode bounds in UTC. `durationSeconds` is the difference in seconds.
        The episode can still grow after a start record. The end reflects the final saved bounds and severity.
        A detection of the same kind as the open episode extends it, and a detection matching an episode saved within
        the last few seconds extends that row instead of saving a duplicate, so each slowdown has one start and one end.
        A start without an end means the app exited abruptly; the SQLite row keeps the last saved bounds. If an
        `eventId` ever has more than one end (an episode resumed by a restart within seconds), the last one is final.
        Older data can hold duplicate rows with the same summary a second or two apart, saved by copies of the app
        that ran at the same time; treat them as one slowdown.

        `triggerSample` contains the system reading from the first saved detection at start and the last saved
        detection at end. The SQLite trigger columns describe the initial detection.

        | Trigger fields | Units or meaning |
        | --- | --- |
        | `timestampUtc` | ISO-8601 UTC capture time |
        | `cpuUsagePercent`, `memoryUsedPercent`, `commitUsedPercent`, `diskActiveTimePercent`, `gpuUsagePercent`, `gpuMemoryUsedPercent` | Percent |
        | `cpuFrequencyMHz` | MHz |
        | `cpuQueueLength` | Threads waiting to run |
        | `diskQueueLength` | I/O requests |
        | `availableMemoryMb`, `topProcessMemoryMb`, `gpuDedicatedMemoryMb`, `gpuSharedMemoryMb` | MiB |
        | `diskReadMbPerSec`, `diskWriteMbPerSec` | MiB per second |
        | `diskAverageResponseMs`, `networkLatencyMs`, `frameTimeMs`, `frameTimeP95Ms`, `inputLatencyMs`, `renderLatencyMs` | Milliseconds |
        | `networkReceiveKbps`, `networkSendKbps` | 1,024 bits per second |
        | `networkRetransmitsPerSec` | Retransmissions per second |
        | `gpuTemperatureCelsius` | Degrees Celsius |
        | `topProcessName`, `gameProcessName` | Process names |
        | `gamingTelemetryActive`, `variableRefreshRateEnabled`, `gameModeEnabled` | Boolean flags |
        | `framesPerSecond` | Frames per second |
        | `displayRefreshRateHz` | Hz |
        | `uptime` | Time since boot, in .NET TimeSpan string format `[days.]hh:mm:ss[.fffffff]` |

        ## `log`

        `category` names the logger. `level` is `Information`, `Warning`, `Error`, or `Critical`.
        `eventId` is the numeric logging event ID for that category, independent of the SQLite episode ID.
        `message` is the rendered log message. When present, `exception` contains `type` (the .NET type name),
        `message`, and `stack` (when available). The retention worker writes cleanup results at Information level.

        ## SQLite and retention

        Database path: `{{databasePath}}`

        | Source | Contents | Retention field | Current window |
        | --- | --- | --- | --- |
        | `metric_samples` | Detailed readings, typically every five seconds | `rawSampleRetentionHours` | {{retention.RawSampleRetentionHours}} hours |
        | `performance_events` | One row per slowdown episode, with the original trigger columns | `eventRetentionDays` | {{retention.EventRetentionDays}} days |
        | `app_memory_samples` | Per-app process count, memory, and CPU observations by minute | `appMemoryRetentionDays` | {{retention.AppMemoryRetentionDays}} days |
        | `daily_summaries` | Local-day sample counts and CPU, memory, and disk aggregates folded from pruned samples | `dailySummaryRetentionDays` | {{retention.DailySummaryRetentionDays}} days |
        | `drive_space_samples` | Total and free bytes per fixed drive, every 10 minutes while the app runs | `driveSpaceRetentionDays` | {{retention.DriveSpaceRetentionDays}} days |
        | `perf-*.jsonl` | This export | `agentLogRetentionDays` | {{retention.AgentLogRetentionDays}} days |

        JSONL cleanup checks the date in each filename on startup and once per local day, allowing for the
        hourly wake-up on idle systems. A file is eligible once its local date is more than the configured
        number of calendar days before today. SQLite tables are trimmed on their respective maintenance passes.

        ## Analysis recipes

        1. To find the worst slowdowns this week, read `slowdown` end records whose episode overlaps the last seven
           days. Rank by severity and duration, then inspect `foregroundApp`, `likelyCause` and `triggerSample`.
           Check unpaired starts and SQLite for episodes still in progress or interrupted by an abrupt app exit.
        2. Join `minute` records by `minuteStartedAtUtc` from several minutes before the slowdown through several
           minutes after. Compare CPU, memory and available RAM, disk queue and response time, and network rates.
           Use nearby `log` warnings to tell telemetry gaps apart from genuine periods of low activity.
        3. For finer detail, query `metric_samples` by `timestamp_utc` around an episode or join `performance_events.id`
           to the exported slowdown ID. Use `app_memory_samples` to investigate which apps grew during that window.

        From the logs folder in PowerShell, list completed episodes:

        ```powershell
        Get-Content -Path perf-*.jsonl -Encoding UTF8 | ForEach-Object { ConvertFrom-Json -InputObject $_ -ErrorAction SilentlyContinue } | Where-Object { $_.type -eq 'slowdown' -and $_.phase -eq 'end' } | Select-Object startedAtUtc, severity, durationSeconds, foregroundApp, likelyCause
        ```

        From a Python prompt in the logs folder, list minute CPU rollups:

        ```python
        import json, pathlib; rows = (json.loads(line) for p in sorted(pathlib.Path.cwd().glob("perf-*.jsonl")) for line in p.read_text(encoding="utf-8").splitlines()); print(*((r["minuteStartedAtUtc"], r.get("cpuUsagePercent")) for r in rows if r["type"] == "minute"), sep="\n")
        ```

        To open SQLite read-only in Python, replace the path below with the database path above. `as_uri()`
        escapes the path, and `?mode=ro` with `uri=True` opens the `file:` URI read-only.

        ```python
        from pathlib import Path
        import sqlite3

        db = Path(r"C:\path\to\performance-tracker.db")
        with sqlite3.connect(db.resolve().as_uri() + "?mode=ro", uri=True) as conn:
            print(conn.execute("SELECT id, started_at_utc, foreground_app FROM performance_events ORDER BY started_at_utc DESC LIMIT 10").fetchall())
        ```
        """;
}
