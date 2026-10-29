using Automaton.UI.Models;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// When a failed remote transcript load may replace the chat with an error. The 29 Oct 2026
/// reset: a load sent while the mesh was reconnecting timed out a minute later, after a newer
/// load had shown the chat and a turn was streaming into it, and replaced everything.
/// </summary>
public sealed class TranscriptLoadStalenessTests
{
    private static ChatSessionState NewSession() => new()
    {
        Key = "remote:device:thread",
        WorkingDirectory = string.Empty,
        PersistencePath = string.Empty,
        Messages = [],
        Context = null!,
        PersistenceService = null!
    };

    [Fact]
    public void LatestLoadFailingWithNothingElseGoingOnIsShown()
    {
        var session = NewSession();
        var load = session.BeginTranscriptLoad();

        Assert.Null(session.WhyTranscriptLoadFailureIsStale(load, silent: false));
    }

    [Fact]
    public void OlderLoadFailingAfterANewerOneSucceededIsNotShown()
    {
        var session = NewSession();
        var first = session.BeginTranscriptLoad();
        var second = session.BeginTranscriptLoad();
        session.MarkTranscriptLoadSucceeded(second);

        var reason = session.WhyTranscriptLoadFailureIsStale(first, silent: false);

        Assert.NotNull(reason);
        Assert.Contains("succeeded", reason);
    }

    [Fact]
    public void OlderLoadFailingWhileANewerOneIsPendingIsNotShown()
    {
        var session = NewSession();
        var first = session.BeginTranscriptLoad();
        session.BeginTranscriptLoad();

        Assert.NotNull(session.WhyTranscriptLoadFailureIsStale(first, silent: false));
    }

    [Fact]
    public void LoadFailingDuringATurnIsNotShown()
    {
        var session = NewSession();
        var load = session.BeginTranscriptLoad();
        session.IsRemoteTurnInFlight = true;

        var reason = session.WhyTranscriptLoadFailureIsStale(load, silent: false);

        Assert.NotNull(reason);
        Assert.Contains("turn", reason);
    }

    [Fact]
    public void BackgroundRefreshFailingIsNotShown()
    {
        var session = NewSession();
        var load = session.BeginTranscriptLoad();

        Assert.NotNull(session.WhyTranscriptLoadFailureIsStale(load, silent: true));
    }

    [Fact]
    public void SucceededGenerationNeverMovesBackwards()
    {
        var session = NewSession();
        var first = session.BeginTranscriptLoad();
        var second = session.BeginTranscriptLoad();
        var third = session.BeginTranscriptLoad();
        session.MarkTranscriptLoadSucceeded(second);
        session.MarkTranscriptLoadSucceeded(first);

        // Third is the latest; only second succeeded, which is older, so third's failure shows.
        Assert.Null(session.WhyTranscriptLoadFailureIsStale(third, silent: false));
        Assert.NotNull(session.WhyTranscriptLoadFailureIsStale(first, silent: false));
    }
}
