using System.Collections.Concurrent;
using Automaton.Core.Services.WebUi;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Covers the rule that a browser only ever gets in by being approved at the
/// desktop, and that an approval, once given, is revocable and does expire.
/// </summary>
public sealed class WebUiSessionServiceTests
{
    [Fact]
    public void BeginPairing_RaisesPromptAndGrantsNothingYet()
    {
        var store = new FakeStore();
        var service = new WebUiSessionService(store);

        WebUiPairingRequest? prompted = null;
        service.PairingRequested += (_, request) => prompted = request;

        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        Assert.NotNull(prompted);
        Assert.Same(pairing, prompted);
        Assert.False(pairing.Completion.IsCompleted);
        Assert.Empty(store.Records);
    }

    [Fact]
    public void BeginPairing_IssuesSixDigitCode()
    {
        var service = new WebUiSessionService(new FakeStore());

        var pairing = service.BeginPairing("10.0.0.1", "Safari");

        Assert.Equal(6, pairing.Code.Length);
        Assert.True(pairing.Code.All(char.IsAsciiDigit));
    }

    [Fact]
    public async Task Approve_CompletesBrowserWithAValidToken()
    {
        var service = new WebUiSessionService(new FakeStore());
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        var returned = service.Approve(pairing.Id);
        var delivered = await pairing.Completion;

        Assert.NotNull(returned);
        Assert.Equal(returned, delivered);
        Assert.True(service.TryValidate(delivered));
    }

    [Fact]
    public void Approve_StoresOnlyAHashOfTheToken()
    {
        var store = new FakeStore();
        var service = new WebUiSessionService(store);
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        var token = service.Approve(pairing.Id);

        // A stolen database must not hand anyone a usable cookie.
        var record = Assert.Single(store.Records.Values);
        Assert.NotEqual(token, record.TokenHash);
        Assert.DoesNotContain(token!, record.TokenHash);
    }

    [Fact]
    public async Task Deny_ReleasesTheBrowserWithNothing()
    {
        var store = new FakeStore();
        var service = new WebUiSessionService(store);
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        service.Deny(pairing.Id);

        Assert.Null(await pairing.Completion);
        Assert.Empty(store.Records);
    }

    [Fact]
    public void Approve_IsSingleUse()
    {
        var service = new WebUiSessionService(new FakeStore());
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        Assert.NotNull(service.Approve(pairing.Id));

        // Replaying the id must not mint a second session.
        Assert.Null(service.Approve(pairing.Id));
    }

    [Fact]
    public void Approve_RejectsAnUnknownRequestId()
    {
        var service = new WebUiSessionService(new FakeStore());

        Assert.Null(service.Approve("not-a-real-request"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a-token-nobody-issued")]
    public void TryValidate_RejectsAnythingNotIssued(string? token)
    {
        var service = new WebUiSessionService(new FakeStore());

        Assert.False(service.TryValidate(token));
    }

    [Fact]
    public void TryValidate_RejectsAndDropsAnExpiredSession()
    {
        var store = new FakeStore();
        var service = new WebUiSessionService(store);
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");
        var token = service.Approve(pairing.Id)!;

        // Wind the stored expiry into the past, as time would.
        var hash = store.Records.Keys.Single();
        store.Records[hash] = store.Records[hash] with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };

        Assert.False(service.TryValidate(token));
        Assert.Empty(store.Records);
    }

    [Fact]
    public void TryValidate_RefreshesLastSeen()
    {
        var store = new FakeStore();
        var service = new WebUiSessionService(store);
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");
        var token = service.Approve(pairing.Id)!;

        var hash = store.Records.Keys.Single();
        store.Records[hash] = store.Records[hash] with { LastSeenAt = DateTimeOffset.UtcNow.AddDays(-3) };

        Assert.True(service.TryValidate(token));
        Assert.True(store.Records[hash].LastSeenAt > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void RevokeAll_SignsEveryBrowserOut()
    {
        var service = new WebUiSessionService(new FakeStore());
        var first = service.Approve(service.BeginPairing("10.0.0.1", "Firefox").Id)!;
        var second = service.Approve(service.BeginPairing("10.0.0.2", "Chrome").Id)!;

        Assert.Equal(2, service.RevokeAll());

        Assert.False(service.TryValidate(first));
        Assert.False(service.TryValidate(second));
    }

    [Fact]
    public void ListSessions_ReportsWhatWasApproved()
    {
        var service = new WebUiSessionService(new FakeStore());
        service.Approve(service.BeginPairing("192.168.1.42", "Firefox on Linux").Id);

        var session = Assert.Single(service.ListSessions());

        Assert.Equal("Firefox on Linux", session.Label);
        Assert.Equal("192.168.1.42", session.RemoteHost);
    }

    [Fact]
    public void TryGetPending_FindsARequest()
    {
        var service = new WebUiSessionService(new FakeStore());
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        Assert.True(service.TryGetPending(pairing.Id, out var found));
        Assert.Same(pairing, found);
    }

    [Fact]
    public async Task TryGetPending_StillFindsARequestApprovedBeforeTheBrowserAsked()
    {
        var service = new WebUiSessionService(new FakeStore());
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");

        // The desktop can be clicked before the browser's poll reaches the
        // server. The browser must still be able to collect its token.
        var token = service.Approve(pairing.Id);

        Assert.True(service.TryGetPending(pairing.Id, out var found));
        Assert.Equal(token, await found.Completion);
    }

    [Fact]
    public void TryGetPending_RejectsAnUnknownId()
    {
        var service = new WebUiSessionService(new FakeStore());

        Assert.False(service.TryGetPending("never-existed", out _));
    }

    [Fact]
    public async Task Deny_AfterApprove_DoesNotRevokeTheGrantedToken()
    {
        var service = new WebUiSessionService(new FakeStore());
        var pairing = service.BeginPairing("192.168.1.42", "Firefox");
        var token = service.Approve(pairing.Id)!;

        service.Deny(pairing.Id);

        Assert.Equal(token, await pairing.Completion);
        Assert.True(service.TryValidate(token));
    }

    [Fact]
    public async Task BeginPairing_RefusesOnceTooManyAreOutstanding()
    {
        var service = new WebUiSessionService(new FakeStore());

        // Fill the queue with prompts nobody answers.
        for (int i = 0; i < 8; i++)
        {
            service.BeginPairing("10.0.0." + i, "Firefox");
        }

        // A script hammering the endpoint must not grow the queue without bound;
        // the extra request is turned away already-completed, not parked.
        var refused = service.BeginPairing("10.0.0.99", "Firefox");

        Assert.True(refused.Completion.IsCompleted);
        Assert.Null(await refused.Completion);
    }

    [Fact]
    public void TwoPairings_GetDistinctIds()
    {
        var service = new WebUiSessionService(new FakeStore());

        var first = service.BeginPairing("10.0.0.1", "Firefox");
        var second = service.BeginPairing("10.0.0.2", "Chrome");

        Assert.NotEqual(first.Id, second.Id);
    }

    /// <summary>In-memory stand-in for the <c>WebSessions</c> table.</summary>
    private sealed class FakeStore : IWebUiSessionStore
    {
        public ConcurrentDictionary<string, WebUiSessionRecord> Records { get; } = new(StringComparer.Ordinal);

        public void Insert(WebUiSessionRecord record) => Records[record.TokenHash] = record;

        public WebUiSessionRecord? Find(string tokenHash) =>
            Records.TryGetValue(tokenHash, out var record) ? record : null;

        public void Touch(string tokenHash, DateTimeOffset seenAt)
        {
            if (Records.TryGetValue(tokenHash, out var record))
            {
                Records[tokenHash] = record with { LastSeenAt = seenAt };
            }
        }

        public void Delete(string tokenHash) => Records.TryRemove(tokenHash, out _);

        public IReadOnlyList<WebUiSessionRecord> List() =>
            Records.Values.OrderByDescending(r => r.CreatedAt).ToList();

        public int DeleteAll()
        {
            int count = Records.Count;
            Records.Clear();
            return count;
        }
    }
}
