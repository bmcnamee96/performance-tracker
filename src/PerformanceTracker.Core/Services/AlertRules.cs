namespace PerformanceTracker.Core.Services;

public sealed class AlertRules
{
    private static readonly TimeSpan Sustain = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SpaceCooldown = TimeSpan.FromDays(1);
    private readonly Dictionary<string, DateTimeOffset> _growthAlerts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (StorageHealth Health, DateTimeOffset At)> _spaceAlerts = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _highSince;
    private DateTimeOffset? _lastMemoryAlert;
    private double? _alertedAtPercent;
    private double _threshold;

    public bool Memory(DateTimeOffset now, double percent, double threshold, bool quiet)
    {
        if (_threshold != threshold || percent <= threshold)
        {
            _highSince = null;
            _alertedAtPercent = null;
            _threshold = threshold;
        }

        if (percent <= threshold)
        {
            return false;
        }

        _highSince ??= now;
        if (quiet || now - _highSince < Sustain || now - _lastMemoryAlert < Cooldown ||
            percent < _alertedAtPercent + 3)
        {
            return false;
        }

        _lastMemoryAlert = now;
        _alertedAtPercent = percent;
        return true;
    }

    public bool Growth(DateTimeOffset now, string key, bool quiet)
    {
        if (quiet || (_growthAlerts.TryGetValue(key, out DateTimeOffset previous) && now - previous < Cooldown))
        {
            return false;
        }

        _growthAlerts[key] = now;
        return true;
    }

    /// <summary>
    /// Whether to warn that a drive is low on space: once when it becomes low, again if it gets worse, and at most
    /// once a day while it stays the same. Recovering doesn't reset this, so a drive hovering at the limit stays quiet.
    /// </summary>
    public bool LowSpace(DateTimeOffset now, string drive, StorageHealth health, bool quiet)
    {
        if (health == StorageHealth.Ok || quiet)
        {
            return false;
        }

        if (_spaceAlerts.TryGetValue(drive, out (StorageHealth Health, DateTimeOffset At) previous) &&
            health <= previous.Health && now - previous.At < SpaceCooldown)
        {
            return false;
        }

        _spaceAlerts[drive] = (health, now);
        return true;
    }
}
