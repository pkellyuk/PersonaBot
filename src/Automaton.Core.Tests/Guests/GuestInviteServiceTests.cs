using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Guests;

/// <summary>
/// The invite is the only thing between the open internet and a chat, so these run against
/// a real config.db: the claim's single conditional UPDATE is the single-use guarantee.
/// </summary>
public sealed class GuestInviteServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-guest-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private DateTimeOffset _now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private readonly GuestInviteService _service;

    public GuestInviteServiceTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _service = new GuestInviteService(new ConfigDatabaseGuestInviteStore(_database), () => _now);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A pooled handle can outlive the test; the folder is in temp.
        }
    }

    [Fact]
    public void Create_stores_only_a_hash_of_the_link_token()
    {
        var created = _service.Create("state-1", "Chat", "Alice", showHistory: false, historyAnchorId: "m-3");

        Assert.Equal(43, created.Token.Length);
        var rows = _database.Query("SELECT * FROM GuestInvites");
        var row = Assert.Single(rows);
        foreach (var value in row.Values)
        {
            Assert.NotEqual(created.Token, value as string);
        }

        Assert.Equal(GuestInviteService.HashSecret(created.Token), row["TokenHash"]);
        Assert.Equal("m-3", row["HistoryAnchorId"]);
        Assert.Equal(GuestInviteStatus.Waiting, created.Invite.StatusAt(_now));
    }

    [Fact]
    public void Showing_history_drops_the_anchor()
    {
        var created = _service.Create("state-1", "Chat", "Alice", showHistory: true, historyAnchorId: "m-3");

        Assert.True(created.Invite.ShowHistory);
        Assert.Null(created.Invite.HistoryAnchorId);
    }

    [Fact]
    public void A_link_claims_once_and_only_once()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);

        var first = _service.Claim(created.Token, "203.0.113.5");
        var second = _service.Claim(created.Token, "198.51.100.9");

        Assert.True(first.Ok);
        Assert.NotNull(first.SessionToken);
        Assert.False(second.Ok);
        Assert.Null(second.SessionToken);
        Assert.Equal("This invite has already been used.", second.Error);

        var stored = _service.FindById(created.Invite.Id)!;
        Assert.Equal("203.0.113.5", stored.ClaimedFrom);
        Assert.Equal(GuestInviteService.HashSecret(first.SessionToken!), stored.SessionHash);
    }

    [Fact]
    public async Task Browsers_racing_for_one_link_get_exactly_one_winner()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => _service.Claim(created.Token, "10.0.0." + i))));

        Assert.Single(results, result => result.Ok);
    }

    [Fact]
    public void The_cookie_lets_its_guest_in_and_nothing_else_does()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);
        var claim = _service.Claim(created.Token, null);

        Assert.Equal(created.Invite.Id, _service.Validate(claim.SessionToken)!.Id);
        Assert.Null(_service.Validate(created.Token));
        Assert.Null(_service.Validate(null));
        Assert.Null(_service.Validate("not-a-token"));
        Assert.Null(_service.Validate(new string('A', 43)));
    }

    [Fact]
    public void Revoking_ends_the_guest_at_their_next_request_and_tells_listeners()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);
        var claim = _service.Claim(created.Token, null);
        GuestInviteRecord? told = null;
        _service.InviteRevoked += (_, invite) => told = invite;

        Assert.True(_service.Revoke(created.Invite.Id));

        Assert.Null(_service.Validate(claim.SessionToken));
        Assert.Equal(created.Invite.Id, told?.Id);
        Assert.False(_service.Revoke(created.Invite.Id));
        Assert.Equal(GuestInviteStatus.Ended, _service.FindById(created.Invite.Id)!.StatusAt(_now));
    }

    [Fact]
    public void A_revoked_link_cannot_be_claimed()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);
        _service.Revoke(created.Invite.Id);

        var claim = _service.Claim(created.Token, null);

        Assert.False(claim.Ok);
        Assert.Equal("This invite has ended.", claim.Error);
    }

    [Fact]
    public void An_unclaimed_link_lapses_after_its_lifetime()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);
        _now += GuestInviteService.LinkLifetime + TimeSpan.FromSeconds(1);

        var claim = _service.Claim(created.Token, null);

        Assert.False(claim.Ok);
        Assert.Equal("This invite has ended.", claim.Error);
    }

    [Fact]
    public void A_joined_guest_lasts_seven_days_from_joining()
    {
        var created = _service.Create("state-1", "Chat", "Alice", false, null);
        _now += TimeSpan.FromDays(6);
        var claim = _service.Claim(created.Token, null);

        _now += GuestInviteService.SessionLifetime - TimeSpan.FromMinutes(1);
        Assert.NotNull(_service.Validate(claim.SessionToken));

        _now += TimeSpan.FromMinutes(2);
        Assert.Null(_service.Validate(claim.SessionToken));
    }

    [Fact]
    public void Two_live_guests_in_one_chat_cannot_share_a_name()
    {
        _service.Create("state-1", "Chat", "Alice", false, null);

        var refused = Assert.Throws<ArgumentException>(() => _service.Create("state-1", "Chat", "alice", false, null));
        Assert.Contains("already a guest called alice", refused.Message);

        // Another chat, or once the first has ended, is fine.
        _service.Create("state-2", "Other", "Alice", false, null);
        _service.Revoke(_service.ListForChat("state-1").Single().Id);
        _service.Create("state-1", "Chat", "Alice", false, null);
    }

    [Fact]
    public void Create_refuses_a_missing_chat_or_name()
    {
        Assert.Throws<ArgumentException>(() => _service.Create("", "Chat", "Alice", false, null));
        Assert.Throws<ArgumentException>(() => _service.Create("state-1", "Chat", "  ", false, null));
    }

    [Fact]
    public void Ended_invites_are_pruned_after_the_retention_period()
    {
        var old = _service.Create("state-1", "Chat", "Alice", false, null);
        _service.Revoke(old.Invite.Id);
        _now += GuestInviteService.EndedRetention + TimeSpan.FromDays(1);

        _service.Create("state-1", "Chat", "Bob", false, null);

        Assert.Null(_service.FindById(old.Invite.Id));
        Assert.Single(_service.ListForChat("state-1"));
    }

    [Theory]
    [InlineData("https://relay.example.com/", "machine", 8443, "https://relay.example.com")]
    [InlineData("relay.example.com", "machine", 8443, "https://relay.example.com")]
    [InlineData(null, "machine", 8443, "https://machine:8443")]
    [InlineData("", "machine", 443, "https://machine")]
    public void The_link_base_prefers_the_configured_address(string? configured, string machine, int port, string expected)
    {
        Assert.Equal(expected, GuestInviteService.ResolveLinkBase(configured, machine, port));
        Assert.Equal(expected + "/guest/i/abc", GuestInviteService.BuildLink(expected, "abc"));
    }
}
