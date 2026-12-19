using System.Data.Common;
using PerformanceTracker.Core.Interfaces;
using PerformanceTracker.Core.Models;
using PerformanceTracker.Core.Services;
using PerformanceTracker.Infrastructure.Logging;

namespace PerformanceTracker.Infrastructure.Services;

/// <summary>
/// Owns the open slowdown episode: one saved row and one exported start/end pair per slowdown. The row is extended
/// in place while detections continue, and the episode closes when the cooldown passes or the app stops.
/// </summary>
public sealed class SlowdownEpisodeRecorder : IDisposable
{
    /// <summary>How long closing waits for an in-flight save, or for a retried final save, before moving on.</summary>
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    private readonly ISampleRepository _repository;
    private readonly AgentLogWriter _agentLog;
    private readonly TimeSpan _cooldown;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PerformanceEvent? _episode;
    private long _episodeId;
    private bool _unsaved;
    private DateTimeOffset _lastDetectionUtc;
    private volatile bool _stopped;

    public SlowdownEpisodeRecorder(ISampleRepository repository, AgentLogWriter agentLog, TimeSpan cooldown)
    {
        _repository = repository;
        _agentLog = agentLog;
        _cooldown = cooldown < TimeSpan.Zero ? TimeSpan.Zero : cooldown;
    }

    /// <summary>The episode that is still open, with its latest bounds, or null.</summary>
    public PerformanceEvent? OpenEpisode => _episode;

    /// <summary>The saved row id of <see cref="OpenEpisode"/>, or null.</summary>
    public long? OpenEpisodeId => _episode is null ? null : _episodeId;

    /// <summary>
    /// Extends the open episode with <paramref name="detected"/>, or closes it and opens a new one. Before inserting,
    /// the repository joins a matching row another writer saved moments ago instead of duplicating it.
    /// </summary>
    public async Task RecordAsync(PerformanceEvent detected, CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped)
            {
                return;
            }

            _lastDetectionUtc = detected.EndedAtUtc;
            if (_episode is not null && EventMerging.TryExtendOpen(_episode, detected) is { } extended)
            {
                // Keep the newer bounds even if saving fails, so closing can retry and export them.
                _episode = extended;
                _unsaved = true;
                await _repository.UpdatePerformanceEventAsync(_episodeId, extended, cancellationToken).ConfigureAwait(false);
                _unsaved = false;
                return;
            }

            await CloseCurrentAsync(cancellationToken).ConfigureAwait(false);
            SavedPerformanceEvent saved = await _repository
                .SaveOrExtendPerformanceEventAsync(detected, EventMerging.DuplicateWindow, cancellationToken)
                .ConfigureAwait(false);
            _episode = saved.Event;
            _episodeId = saved.Id;
            _unsaved = false;
            // A joined row already has a start record from the writer that inserted it.
            if (saved.IsNew && _agentLog.Enabled)
            {
                _agentLog.Write(SlowdownLogRecord.FromEpisode("start", saved.Id, saved.Event));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Closes the open episode once no detection has arrived for longer than the cooldown.</summary>
    public async Task CloseIfExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_episode is not null && now - _lastDetectionUtc > _cooldown)
            {
                await CloseCurrentAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Closes the open episode for good when the app stops: saves its final bounds if the last save failed and queues
    /// its end record. Later detections are ignored. Safe to call more than once.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        bool entered = _gate.Wait(0, CancellationToken.None);
        if (!entered)
        {
            try
            {
                entered = await _gate.WaitAsync(CloseWait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The shutdown budget is spent. Still queue the end record below.
            }
        }

        try
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            // The final save gets its own short budget, since the host's token may already be cancelled. Without the
            // gate a save is stuck, so skip the database and only export.
            await CloseCurrentAsync(CancellationToken.None, persist: entered).ConfigureAwait(false);
        }
        finally
        {
            if (entered)
            {
                _gate.Release();
            }
        }
    }

    /// <summary>Stops recording. Call after <see cref="StopAsync"/>; a reading that outlives shutdown is then ignored.</summary>
    public void Dispose()
    {
        _stopped = true;
        _gate.Dispose();
    }

    private async Task CloseCurrentAsync(CancellationToken cancellationToken, bool persist = true)
    {
        if (_episode is not { } episode)
        {
            return;
        }

        long id = _episodeId;
        _episode = null;
        if (_unsaved && persist)
        {
            try
            {
                using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(CloseWait);
                await _repository.UpdatePerformanceEventAsync(id, episode, budget.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is DbException or OperationCanceledException or IOException)
            {
                // The end record still carries the final bounds.
            }
        }

        _unsaved = false;
        if (_agentLog.Enabled)
        {
            _agentLog.Write(SlowdownLogRecord.FromEpisode("end", id, episode));
        }
    }
}
