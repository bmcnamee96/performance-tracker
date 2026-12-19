using System.Security.Cryptography;
using System.Text;

namespace PerformanceTracker.Infrastructure.Services;

/// <summary>
/// Keeps one tracker per signed-in user and database. Copies that share a database (the installed app and a dev
/// build, for example) would otherwise each save every reading and slowdown. The name is derived from the database
/// path, not the exe path, so every build that writes the same database shares one guard.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string NamePrefix = @"Local\PerformanceTracker.Instance.";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showRequests;
    private RegisteredWaitHandle? _listener;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle showRequests)
    {
        _mutex = mutex;
        _showRequests = showRequests;
    }

    /// <summary>Name of the mutex held by the running tracker for <paramref name="databasePath"/>.</summary>
    public static string GetMutexName(string databasePath) => NamePrefix + GetKey(databasePath);

    /// <summary>Name of the event a second launch sets to ask the running tracker to show its window.</summary>
    public static string GetShowEventName(string databasePath) => NamePrefix + GetKey(databasePath) + ".Show";

    /// <summary>
    /// Returns the guard when this process is the only tracker for <paramref name="databasePath"/>. Otherwise asks the
    /// running copy to show its window (when <paramref name="showExisting"/> is set) and returns null. The guard is
    /// owned by the calling thread, so dispose it on the same thread.
    /// </summary>
    public static SingleInstanceGuard? TryAcquire(string databasePath, bool showExisting)
    {
        Mutex mutex = new(initiallyOwned: false, GetMutexName(databasePath));
        // Both copies open the same auto-reset event. A request sent while the first copy is still starting stays
        // signaled until it starts listening.
        EventWaitHandle showRequests = new(initialState: false, EventResetMode.AutoReset, GetShowEventName(databasePath));
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // The previous tracker exited without releasing it (crash or kill). This process now owns it.
            acquired = true;
        }

        if (acquired)
        {
            return new SingleInstanceGuard(mutex, showRequests);
        }

        if (showExisting)
        {
            showRequests.Set();
        }

        showRequests.Dispose();
        mutex.Dispose();
        return null;
    }

    /// <summary>Calls <paramref name="onShowRequested"/> on a thread-pool thread whenever another launch asks to show the window.</summary>
    public void ListenForShowRequests(Action onShowRequested)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _listener ??= ThreadPool.RegisterWaitForSingleObject(
            _showRequests,
            (_, _) => onShowRequested(),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _listener?.Unregister(null);
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Disposed from a thread that doesn't own it. Windows releases it when the process exits.
        }

        _mutex.Dispose();
        _showRequests.Dispose();
    }

    /// <summary>Case-insensitive, length-limited key for a database path (kernel object names can't contain '\').</summary>
    internal static string GetKey(string databasePath)
    {
        string normalized = Path.GetFullPath(databasePath).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)), 0, 8);
    }
}
