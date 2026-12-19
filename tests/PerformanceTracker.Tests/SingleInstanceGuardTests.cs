using PerformanceTracker.Infrastructure.Services;
using Xunit;

namespace PerformanceTracker.Tests;

/// <summary>Mutexes belong to a thread, so each simulated app copy runs on its own thread.</summary>
public sealed class SingleInstanceGuardTests
{
    private static string UniqueDatabasePath() => Path.Combine(Path.GetTempPath(), $"guard-{Guid.NewGuid():N}", "tracker.db");

    [Fact]
    public void SecondCopyExitsAndAsksTheFirstToShowItsWindow()
    {
        string databasePath = UniqueDatabasePath();
        using ManualResetEventSlim shown = new();
        using ManualResetEventSlim firstReady = new();
        using ManualResetEventSlim releaseFirst = new();
        Thread first = new(() =>
        {
            using SingleInstanceGuard guard = SingleInstanceGuard.TryAcquire(databasePath, showExisting: true)
                ?? throw new InvalidOperationException("The first copy should own the guard.");
            guard.ListenForShowRequests(shown.Set);
            firstReady.Set();
            releaseFirst.Wait(TimeSpan.FromSeconds(10));
        });
        first.Start();
        Assert.True(firstReady.Wait(TimeSpan.FromSeconds(10)));

        SingleInstanceGuard? second = RunOnNewThread(() => SingleInstanceGuard.TryAcquire(databasePath, showExisting: true));

        Assert.Null(second);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(10)));
        releaseFirst.Set();
        first.Join();

        // Once the first copy exits, a new launch takes over.
        bool reacquired = RunOnNewThread(() =>
        {
            using SingleInstanceGuard? guard = SingleInstanceGuard.TryAcquire(databasePath, showExisting: true);
            return guard is not null;
        });
        Assert.True(reacquired);
    }

    [Fact]
    public void MinimizedSecondLaunchDoesNotShowTheWindow()
    {
        string databasePath = UniqueDatabasePath();
        using SingleInstanceGuard guard = SingleInstanceGuard.TryAcquire(databasePath, showExisting: false)
            ?? throw new InvalidOperationException("The first copy should own the guard.");
        using ManualResetEventSlim shown = new();
        guard.ListenForShowRequests(shown.Set);

        Assert.Null(RunOnNewThread(() => SingleInstanceGuard.TryAcquire(databasePath, showExisting: false)));
        Assert.False(shown.Wait(TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void AbandonedGuardIsTakenOver()
    {
        string databasePath = UniqueDatabasePath();
        // A copy that dies without releasing the mutex (the thread exit stands in for a killed process).
        Assert.NotNull(RunOnNewThread(() => SingleInstanceGuard.TryAcquire(databasePath, showExisting: false)));

        using SingleInstanceGuard? next = SingleInstanceGuard.TryAcquire(databasePath, showExisting: false);

        Assert.NotNull(next);
    }

    [Fact]
    public void InstalledAndDevBuildsShareTheGuardForTheSameDatabase()
    {
        string databasePath = UniqueDatabasePath();

        Assert.Equal(SingleInstanceGuard.GetMutexName(databasePath), SingleInstanceGuard.GetMutexName(databasePath.ToUpperInvariant()));
        Assert.NotEqual(SingleInstanceGuard.GetMutexName(databasePath), SingleInstanceGuard.GetMutexName(UniqueDatabasePath()));
        Assert.StartsWith(@"Local\PerformanceTracker.Instance.", SingleInstanceGuard.GetMutexName(databasePath), StringComparison.Ordinal);
        Assert.NotEqual(@"Local\PerformanceTracker.ProcessActions", SingleInstanceGuard.GetMutexName(databasePath));
    }

    private static T RunOnNewThread<T>(Func<T> action)
    {
        T result = default!;
        Thread thread = new(() => result = action());
        thread.Start();
        thread.Join();
        return result;
    }
}
