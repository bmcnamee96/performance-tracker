# Configuration and Secret Handling

This project is designed to avoid tracked secrets by default.

## Current Configuration Model

- `src/PerformanceTracker.Desktop/appsettings.json` contains safe, non-secret defaults.
- `appsettings.Development.json` is supported for local overrides and is ignored by git.
- No `.env` file is required for the current local-only MVP scaffold.

## Public Repo Rules

- Never commit API keys, tokens, machine names, or exported personal telemetry.
- Never commit local SQLite databases or logs.
- Never store secrets in `README.md`, issue reports, screenshots, or sample JSON.

## Local Overrides

Create `src/PerformanceTracker.Desktop/appsettings.Development.json` only on your machine when you need local tuning. Example categories for local-only overrides:

- sample interval experimentation
- retention tuning
- temporary diagnostic logging changes

## Collector Telemetry Toggles

- `Collector.EnableExtendedWindowsMetrics` defaults to `true` so deeper disk, GPU, and network fields can be populated when the collector starts emitting them.
- `Collector.EnableGamingTelemetry` defaults to `false` to preserve the current low-overhead behavior until game-focused capture is explicitly enabled.
- `Collector.CapturePerProcessGpuMetrics` and `Collector.CaptureNetworkLatencyMetrics` default to `false` because they may require more expensive collection paths on some systems.
- Additional collector thresholds for GPU load, disk queue/response time, network latency, FPS, and frame/input/render latency are safe tracked defaults only. Tune them locally if your machine needs different alert thresholds.

## Storage

- The **Storage** tab records total and free space for each fixed drive every 10 minutes while the app runs, and shows how fast each drive is filling up.
- `Retention.DriveSpaceRetentionDays` defaults to `90`. Older drive readings are deleted each time a new one is stored.
- **Scan folders** measures caches, temporary files, your user folders and the biggest folders in your user profile. It only reads; the only thing it can delete is the Recycle Bin, and only after you confirm.
- A drive counts as running low below 20 GB free (or 10% free on drives with less than 1 TB), and almost full below 5 GB (or 5% free on drives with less than 1 TB). The low-space notification can be turned off in **Settings → Notifications**.

## Logs for AI analysis

- `AgentLog.Enabled` defaults to `true` and controls the local JSONL export.
- `AgentLog.IncludeMinuteRollups` defaults to `true`. Set it to `false` to keep exporting sessions, episodes, and app messages without the minute readings.
- `AgentLog.RetentionDays` defaults to `30`. The app removes daily files whose local dates are older than that window on startup and during daily cleanup.
- `PERFORMANCE_TRACKER_DATABASE` can override the SQLite file path. The export goes into the `logs` folder alongside that file, and its generated `README.md` describes the schema and retention windows.
- Only one copy of the app runs per database and signed-in user. Launching another copy (the installed app or a dev build) brings the running copy's window forward and exits; a `--minimized` launch exits quietly. To run a dev build next to the installed app, point `PERFORMANCE_TRACKER_DATABASE` at a different file.
- Restart the app after changing these settings.

### T3 Code analysis

- `AgentLog.T3Project` is the project path or ID passed to T3 Code. The default is `C:\Dev\performance-tracker`.
- `AgentLog.T3CliPath` can set the full path to the CLI. When empty, the app looks at `T3CODE_CLI_PATH`, then uses `%USERPROFILE%\.t3\bin\t3.cmd`. Open T3 Code once to set up its CLI.
- `AgentLog.T3Agents` lists the selectable agents. Each entry has `Name`, `Provider` (the T3 provider instance ID), `Model`, and optional `Options` with model-specific keys and values. The built-in **Project default** uses the project's configured model. Edit the array in `appsettings.json` to replace the available agents. Entries in `appsettings.Development.json` merge with the main file by index.
- Sending starts a thread with paths, timestamps, and the question. The selected agent reads the files it needs for the analysis.

## Local Schema Evolution

- The SQLite repository now applies additive column migrations on startup for new telemetry fields instead of requiring you to delete an existing local database.
- New telemetry columns are nullable or have conservative defaults so older rows remain readable after the schema expands.

If the project later introduces real secrets, store them in Windows-managed secure storage or another local secret store rather than tracked config files.
