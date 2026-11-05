using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Automaton.Core.Streaming;
using Automaton.Desktop.Services.Guests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The guest routes sit on the open internet with no other gate (GUESTS.md), so these cover
/// the boundary: what a link, a preview bot, a second browser and a revoked guest can get.
/// </summary>
public sealed class GuestEndpointsTests : IAsyncLifetime
{
    private const string Origin = "http://localhost";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-guest-endpoint-tests", Guid.NewGuid().ToString("N"));
    private readonly string _stateId = "guest-endpoint-" + Guid.NewGuid().ToString("N");
    private readonly List<Message> _saved = new();
    private readonly Runner _runner = new();
    private IHost _host = null!;
    private GuestInviteService _invites = null!;
    private GuestChatService _chats = null!;

    public async Task InitializeAsync()
    {
        _invites = new GuestInviteService(new ConfigDatabaseGuestInviteStore(new ConfigDatabase(Path.Combine(_directory, "config.db"))));
        _chats = new GuestChatService(_invites, () => _runner, _ => Task.FromResult<IReadOnlyList<Message>?>(_saved.ToList()));
        var hub = new GuestHub(_invites, _chats);

        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .Configure(app =>
                {
                    app.UseWebSockets();
                    GuestEndpoints.Map(app, _invites, hub);
                }))
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _chats.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private HttpClient Client() => _host.GetTestClient();

    private GuestInviteCreated Invite(string name = "Alice") => _invites.Create(_stateId, "Operator's tax chat", name, false, null);

    private static HttpRequestMessage Join(string token, string? origin = Origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/guest/i/{token}/join");
        if (origin != null)
        {
            request.Headers.Add("Origin", origin);
        }

        return request;
    }

    private static string CookieValue(HttpResponseMessage response)
    {
        var header = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        var pair = header.Split(';')[0];
        Assert.StartsWith(GuestEndpoints.CookieName + "=", pair);
        return pair[(GuestEndpoints.CookieName.Length + 1)..];
    }

    private async Task<string> JoinedCookieAsync(GuestInviteCreated created)
    {
        using var client = Client();
        var response = await client.SendAsync(Join(created.Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return CookieValue(response);
    }

    [Fact]
    public async Task Opening_the_link_shows_the_guest_their_name_but_claims_nothing_and_names_no_chat()
    {
        var created = Invite();
        using var client = Client();

        // Twice, as a chat app's preview bot and then the guest would.
        var preview = await client.GetAsync($"/guest/i/{created.Token}");
        var body = await client.GetStringAsync($"/guest/i/{created.Token}");

        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.False(preview.Headers.Contains("Set-Cookie"));
        Assert.Contains("Hi Alice", body);
        Assert.DoesNotContain("tax", body);
        Assert.Equal(GuestInviteStatus.Waiting, _invites.FindById(created.Invite.Id)!.StatusAt(_invites.Now));
        Assert.Equal("no-referrer", preview.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task Join_sets_a_scoped_httponly_cookie_once()
    {
        var created = Invite();
        using var client = Client();

        var first = await client.SendAsync(Join(created.Token));
        var second = await client.SendAsync(Join(created.Token));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/guest", cookie, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.Gone, second.StatusCode);
        Assert.False(second.Headers.Contains("Set-Cookie"));
        Assert.Contains("already been used", await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Join_from_another_site_or_with_no_origin_is_refused()
    {
        var created = Invite();
        using var client = Client();

        var foreign = await client.SendAsync(Join(created.Token, "https://evil.example"));
        var bare = await client.SendAsync(Join(created.Token, origin: null));

        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, bare.StatusCode);
        Assert.Equal(GuestInviteStatus.Waiting, _invites.FindById(created.Invite.Id)!.StatusAt(_invites.Now));
    }

    [Fact]
    public async Task A_used_link_lets_its_own_browser_back_in_and_turns_others_away()
    {
        var created = Invite();
        var cookie = await JoinedCookieAsync(created);

        using var mine = new HttpRequestMessage(HttpMethod.Get, $"/guest/i/{created.Token}");
        mine.Headers.Add("Cookie", $"{GuestEndpoints.CookieName}={cookie}");
        using var client = Client();
        var back = await client.SendAsync(mine);
        var other = await client.GetAsync($"/guest/i/{created.Token}");

        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.Equal("/guest/", back.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Gone, other.StatusCode);
    }

    [Fact]
    public async Task The_chat_page_needs_the_cookie_and_revoking_ends_it()
    {
        var created = Invite();
        var cookie = await JoinedCookieAsync(created);
        using var client = Client();

        var without = await client.GetAsync("/guest/");
        using var with = new HttpRequestMessage(HttpMethod.Get, "/guest/");
        with.Headers.Add("Cookie", $"{GuestEndpoints.CookieName}={cookie}");
        var page = await client.SendAsync(with);

        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("You are chatting as", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single());

        _invites.Revoke(created.Invite.Id);
        using var after = new HttpRequestMessage(HttpMethod.Get, "/guest/");
        after.Headers.Add("Cookie", $"{GuestEndpoints.CookieName}={cookie}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(after)).StatusCode);
    }

    [Fact]
    public async Task Unknown_and_malformed_links_are_not_found()
    {
        using var client = Client();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/guest/i/" + new string('A', 43))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/guest/i/short")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/guest/anything")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Join(new string('B', 43)))).StatusCode);
    }

    [Fact]
    public async Task The_socket_needs_the_cookie_and_the_pages_origin()
    {
        var created = Invite();
        var cookie = await JoinedCookieAsync(created);

        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(null, Origin));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(cookie, "https://evil.example"));
        using var socket = await ConnectAsync(cookie, Origin);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task A_guest_socket_greets_sends_a_guest_turn_and_is_closed_when_revoked()
    {
        _saved.Add(new Message { Id = "1", Role = "user", Content = "Owner's secret from before" });
        var created = _invites.Create(_stateId, "Chat", "Alice", false, historyAnchorId: "1");
        var cookie = await JoinedCookieAsync(created);
        using var socket = await ConnectAsync(cookie, Origin);

        var hello = await ReceiveEventAsync(socket, "hello");
        Assert.Equal("Alice", hello.GetProperty("guestName").GetString());
        var transcript = await ReceiveEventAsync(socket, "transcript");
        Assert.Equal(0, transcript.GetProperty("messages").GetArrayLength());

        _saved.Add(new Message { Id = "2", Role = "user", Content = "[Guest Alice] hi" });
        _saved.Add(new Message { Id = "3", Role = "assistant", Content = "Hello Alice" });
        await SendAsync(socket, new { type = "send", text = "hi" });

        var after = await ReceiveEventAsync(socket, "transcript", entries => entries.GetProperty("messages").GetArrayLength() == 2);
        Assert.Equal("you", after.GetProperty("messages")[0].GetProperty("who").GetString());
        var call = Assert.Single(_runner.Calls);
        Assert.Equal((_stateId, "hi", "Alice"), (call.StateId, call.Message, call.Guest.GuestName));

        _invites.Revoke(created.Invite.Id);
        var ended = await ReceiveEventAsync(socket, "ended");
        Assert.Contains("ended", ended.GetProperty("text").GetString());
    }

    private async Task<WebSocket> ConnectAsync(string? cookie, string origin)
    {
        var client = _host.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers["Origin"] = origin;
            if (cookie != null)
            {
                request.Headers["Cookie"] = $"{GuestEndpoints.CookieName}={cookie}";
            }
        };

        return await client.ConnectAsync(new Uri(_host.GetTestServer().BaseAddress, "/guest/ws"), CancellationToken.None);
    }

    private static Task SendAsync(WebSocket socket, object payload) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Reads frames until one of <paramref name="name"/> (passing <paramref name="match"/>) arrives.</summary>
    private static async Task<JsonElement> ReceiveEventAsync(WebSocket socket, string name, Func<JsonElement, bool>? match = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException($"socket closed before '{name}' arrived");
            }

            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count));
            var root = document.RootElement;
            if (root.GetProperty("event").GetString() == name && (match == null || match(root)))
            {
                return root.Clone();
            }
        }
    }

    private sealed class Runner : IRemoteConversationService
    {
        public sealed record Call(string StateId, string Message, GuestTurn Guest);

        private readonly List<Call> _calls = new();

        public IReadOnlyList<Call> Calls
        {
            get
            {
                lock (_calls)
                {
                    return _calls.ToArray();
                }
            }
        }

        public Task<RemoteConversationTranscript> SendGuestMessageAsync(
            string stateId, string displayName, string fallbackWorkingDirectory, GuestTurn guest, string guestMessage,
            Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
            CancellationToken cancellationToken = default)
        {
            lock (_calls)
            {
                _calls.Add(new Call(stateId, guestMessage, guest));
            }

            onTextDelta?.Invoke("Hello Alice");
            return Task.FromResult(new RemoteConversationTranscript { StateId = stateId });
        }

        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
            Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, Func<PermissionRequest, Task>? askPermission = null,
            Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null,
            IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void ClearConversation(string stateId)
        {
        }
    }
}
