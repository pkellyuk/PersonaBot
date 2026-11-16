using PersonaBot;
using Xunit;

/// <summary>One PersonaBot per data folder: the lock, its release, and copies on other folders.</summary>
public sealed class SingleInstanceTests
{
    [Fact]
    public void ASecondCopyOnTheSameFolderIsTurnedAwayAndAskedToShow()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pb-single-" + Guid.NewGuid().ToString("N"));
        var other = folder + "-other";
        using var first = SingleInstance.TryAcquire(folder);
        Assert.NotNull(first);
        var shown = new ManualResetEventSlim();
        first!.OnShowRequested(shown.Set);
        // A mutex can be taken again by the thread that holds it, so the "second copy" runs on its own thread.
        var (second, otherFolder, asked) = OnOwnThread(() =>
        {
            var s = SingleInstance.TryAcquire(folder.ToUpperInvariant() + Path.DirectorySeparatorChar);
            var o = SingleInstance.TryAcquire(other);
            var a = SingleInstance.AskRunningToShow(folder);
            var result = (s != null, o != null, a);
            s?.Dispose();
            o?.Dispose();
            return result;
        });
        Assert.False(second, "a second copy on the same folder (written differently) got the lock");
        Assert.True(otherFolder, "a copy on another folder was turned away");
        Assert.True(asked);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)), "the running copy wasn't asked to show");
        first.Dispose();
        // Released: the next copy gets it.
        var afterwards = OnOwnThread(() =>
        {
            using var again = SingleInstance.TryAcquire(folder);
            return again != null;
        });
        Assert.True(afterwards);
    }

    [Fact]
    public void ALockLeftByACrashedCopyIsTakenOver()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pb-single-" + Guid.NewGuid().ToString("N"));
        // A thread that takes the lock and ends without releasing it abandons the mutex, as a crashed process does.
        OnOwnThread(() =>
        {
            var held = SingleInstance.TryAcquire(folder);
            Assert.NotNull(held);
            return 0;
        });
        var taken = OnOwnThread(() =>
        {
            using var again = SingleInstance.TryAcquire(folder);
            return again != null;
        });
        Assert.True(taken);
    }

    private static T OnOwnThread<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.Start();
        thread.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
        return result;
    }
}
