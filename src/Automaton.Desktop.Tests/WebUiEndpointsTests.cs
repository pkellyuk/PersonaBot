using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Automaton.Core.Services.WebUi;
using Automaton.Desktop.Services.WebUi;
using Automaton.UI.Surfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The WebUI is reachable from the network, so these cover the boundary itself:
/// what an unapproved browser can get, and what changes once it is approved.
/// </summary>
public sealed class WebUiEndpointsTests : IAsyncLifetime
{
    private IHost _host = null!;
    private WebUiSessionService _sessions = null!;
    private FakeChatBridge _bridge = null!;

    public async Task InitializeAsync()
    {
        _sessions = new WebUiSessionService(new InMemoryStore());
        _bridge = new FakeChatBridge();
        var hub = new WebUiHub(_bridge);

        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .Configure(app =>
                {
                    app.UseWebSockets();
                    WebUiEndpoints.Map(app, _sessions, hub);
                }))
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync() => await _host.StopAsync();

    private HttpClient CreateClient() => _host.GetTestClient();

    [Fact]
    public async Task Root_ServesTheSignInPageNotTheShell_WhenUnauthenticated()
    {
        using var client = CreateClient();

        var body = await client.GetStringAsync("/");

        Assert.Contains("Request access", body);

        // The Shell is the master's own view; it must not leak to a browser that
        // has not been approved.
        Assert.DoesNotContain("window.automaton", body);
    }

    [Fact]
    public async Task Socket_IsRefused_WhenUnauthenticated()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/webui/ws");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Pair_RaisesThePromptAndReturnsACodeButGrantsNothing()
    {
        using var client = CreateClient();
        WebUiPairingRequest? prompted = null;
        _sessions.PairingRequested += (_, request) => prompted = request;

        var response = await client.PostAsync("/webui/pair", content: null);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(prompted);
        Assert.Equal(prompted!.Code, payload.RootElement.GetProperty("code").GetString());

        // No cookie until a human answers the desktop prompt.
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Pair_RejectsAGetRequest()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/webui/pair");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Wait_SetsTheSessionCookie_OnceApproved()
    {
        using var client = CreateClient();
        WebUiPairingRequest? prompted = null;
        _sessions.PairingRequested += (_, request) => prompted = request;

        var pairResponse = await client.PostAsync("/webui/pair", content: null);
        using var pairing = JsonDocument.Parse(await pairResponse.Content.ReadAsStringAsync());
        var id = pairing.RootElement.GetProperty("id").GetString()!;

        var waiting = client.GetAsync("/webui/wait?id=" + id);
        _sessions.Approve(prompted!.Id);
        var response = await waiting;

        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("approved", result.RootElement.GetProperty("status").GetString());

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("automaton_webui=", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Wait_ReportsDenial()
    {
        using var client = CreateClient();
        WebUiPairingRequest? prompted = null;
        _sessions.PairingRequested += (_, request) => prompted = request;

        var pairResponse = await client.PostAsync("/webui/pair", content: null);
        using var pairing = JsonDocument.Parse(await pairResponse.Content.ReadAsStringAsync());
        var id = pairing.RootElement.GetProperty("id").GetString()!;

        var waiting = client.GetAsync("/webui/wait?id=" + id);
        _sessions.Deny(prompted!.Id);

        using var result = JsonDocument.Parse(await (await waiting).Content.ReadAsStringAsync());
        Assert.Equal("denied", result.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Wait_ReportsExpiredForAnUnknownId()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/webui/wait?id=never-existed");
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal("expired", result.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Root_ServesTheShell_ToAnApprovedBrowser()
    {
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", $"automaton_webui={token}");
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The Shell, plus the bootstrap that turns it into a browser client.
        Assert.Contains("window.automaton", body);
        Assert.Contains("__AUTOMATON_HOSTED__", body);
        Assert.Contains("/webui/ws", body);
    }

    [Fact]
    public async Task Root_SendsHardeningHeaders()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/");

        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task Root_RejectsARevokedCookie()
    {
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;
        _sessions.RevokeAll();

        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", $"automaton_webui={token}");
        var body = await (await client.SendAsync(request)).Content.ReadAsStringAsync();

        Assert.Contains("Request access", body);
        Assert.DoesNotContain("window.automaton", body);
    }

    [Fact]
    public async Task SignOut_ClearsTheCookie()
    {
        using var client = CreateClient();

        var response = await client.PostAsync("/webui/signout", content: null);

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("automaton_webui=", cookie);
        Assert.Contains("expires=Thu, 01 Jan 1970", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Socket_PushesTheCurrentTranscriptOnConnect()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await ReceiveTextAsync(socket);   // tree
        await ReceiveTextAsync(socket);   // models
        await ReceiveTextAsync(socket);   // effort
        var transcript = await ReceiveTextAsync(socket);
        await ReceiveTextAsync(socket);   // attachments
        await ReceiveTextAsync(socket);   // status

        // A browser joining mid-conversation must not be left staring at a blank
        // page until the next token arrives.
        Assert.Contains("TranscriptReset", transcript);
    }

    [Fact]
    public async Task Socket_RoutesATypedMessageToTheMastersComposer()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"sendMessage","text":"hello from the browser"}""");

        await WaitUntilAsync(() => _bridge.Sent.Count == 1);
        Assert.Equal("hello from the browser", _bridge.Sent.Single());
    }

    [Fact]
    public async Task Socket_AnswersAGuestInviteWithItsOutcomeThenTheChatsInvites()
    {
        // GUESTS.md. The fake bridge has no guests, so the default answer - a refusal that
        // says why - is what comes back, followed by the (empty) list for that chat.
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"inviteGuest","key":"chat-1","text":"Alice","options":["history"]}""");

        using var invite = JsonDocument.Parse(await ReceiveTextAsync(socket));
        Assert.Equal("GuestInvite", invite.RootElement.GetProperty("event").GetString());
        Assert.Equal("chat-1", invite.RootElement.GetProperty("key").GetString());
        Assert.False(invite.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("Guest invites are not available here.", invite.RootElement.GetProperty("error").GetString());

        using var list = JsonDocument.Parse(await ReceiveTextAsync(socket));
        Assert.Equal("GuestInvites", list.RootElement.GetProperty("event").GetString());
        Assert.Equal(0, list.RootElement.GetProperty("invites").GetArrayLength());
    }

    [Fact]
    public async Task Socket_IgnoresAMalformedFrameAndStaysOpen()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, "this is not json");
        await SendTextAsync(socket, """{"type":"requestTranscript"}""");

        // The bad frame must not take the connection down with it.
        Assert.Contains("TranscriptReset", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_BroadcastsWhenTheTranscriptChanges()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        _bridge.RaiseChanged();

        Assert.Contains("TranscriptReset", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_PushesTheTreeBeforeTheTranscript()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);

        // Tree first: there is nothing to say about a transcript until the
        // browser can see which chats exist.
        Assert.Contains("TreeUpdate", await ReceiveTextAsync(socket));
        Assert.Contains("ModelsUpdate", await ReceiveTextAsync(socket));
        Assert.Contains("EffortUpdate", await ReceiveTextAsync(socket));
        Assert.Contains("TranscriptReset", await ReceiveTextAsync(socket));
        Assert.Contains("AttachmentsUpdate", await ReceiveTextAsync(socket));
        Assert.Contains("GenerationStatus", await ReceiveTextAsync(socket));
        Assert.Contains("PermissionRequest", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_TellsTheBrowserWhyAMessageWasRefused()
    {
        _bridge.RefuseSendWith = "No chat is open. Pick one from the list first.";
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"sendMessage","text":"hello"}""");

        // The regression this guards: the message used to vanish with no word
        // back, which is indistinguishable from a broken feature.
        var reply = await ReceiveTextAsync(socket);
        Assert.Contains("No chat is open", reply);
        Assert.Empty(_bridge.Sent);
    }

    [Fact]
    public async Task Socket_RoutesANodeSelectionToTheMaster()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"selectNode","key":"selection:thread:p1:t1"}""");

        await WaitUntilAsync(() => _bridge.Selected.Count == 1);
        Assert.Equal("selection:thread:p1:t1", _bridge.Selected.Single());
    }

    [Fact]
    public async Task Socket_RoutesOpeningAStoredConversationToTheMaster()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        // A search hit or a calendar task names a chat by its state id, which
        // is not a tree key, so it travels as its own message.
        await SendTextAsync(socket, """{"type":"openConversation","key":"state-thread-1"}""");

        await WaitUntilAsync(() => _bridge.Opened.Count == 1);
        Assert.Equal("state-thread-1", _bridge.Opened.Single());
        Assert.Empty(_bridge.Selected);
    }

    [Fact]
    public async Task Socket_ServesTheTreeOnRequest()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"requestTree"}""");

        Assert.Contains("TreeUpdate", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_BroadcastsWhenTheTreeChanges()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        _bridge.RaiseTreeChanged();

        Assert.Contains("TreeUpdate", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_SendsTheModelListOnConnect()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await ReceiveTextAsync(socket);   // tree

        var models = await ReceiveTextAsync(socket);
        Assert.Contains("ModelsUpdate", models);
        Assert.Contains("canSelect", models);
    }

    [Fact]
    public async Task Socket_RoutesAModelSwitchToTheMaster()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"selectModel","key":"local::qwen"}""");

        await WaitUntilAsync(() => _bridge.SelectedModels.Count == 1);
        Assert.Equal("local::qwen", _bridge.SelectedModels.Single());
    }

    [Fact]
    public async Task Socket_ServesTheModelListOnRequest()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"requestModels"}""");

        Assert.Contains("ModelsUpdate", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_BroadcastsWhenTheModelListChanges()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        _bridge.RaiseModelsChanged();

        Assert.Contains("ModelsUpdate", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_DescribesWhatAClearWouldDestroy()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"describeClear"}""");

        // The browser names the chat and its size in its own prompt, so the
        // desktop never has to raise one for someone standing elsewhere.
        var reply = await ReceiveTextAsync(socket);
        Assert.Contains("ClearTarget", reply);
        Assert.Contains("Develop", reply);
        Assert.Contains("12", reply);
        Assert.Equal(0, _bridge.ClearCount);
    }

    [Fact]
    public async Task Socket_ReportsWhenThereIsNothingToClear()
    {
        _bridge.NothingToClear = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"describeClear"}""");

        Assert.Contains("\"canClear\":false", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_ClearsOnlyWhenAsked()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        // Describing must never clear - it is the question, not the answer.
        await SendTextAsync(socket, """{"type":"describeClear"}""");
        await ReceiveTextAsync(socket);
        Assert.Equal(0, _bridge.ClearCount);

        await SendTextAsync(socket, """{"type":"clearChat"}""");
        await WaitUntilAsync(() => _bridge.ClearCount == 1);
    }

    [Fact]
    public async Task Socket_SendsGenerationStatusOnConnect()
    {
        _bridge.Busy = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await ReceiveTextAsync(socket);   // tree
        await ReceiveTextAsync(socket);   // models
        await ReceiveTextAsync(socket);   // effort
        await ReceiveTextAsync(socket);   // transcript
        await ReceiveTextAsync(socket);   // attachments

        // Status comes last, and it matters that it does: applying a transcript
        // resets the Shell's status line, so a browser joining mid-reply would
        // otherwise show the master idle while it was working.
        var status = await ReceiveTextAsync(socket);
        Assert.Contains("GenerationStatus", status);
        Assert.Contains("\"isBusy\":true", status);
    }

    [Fact]
    public async Task Socket_BroadcastsWhenGenerationStartsAndStops()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        _bridge.Busy = true;
        _bridge.RaiseStatusChanged();
        Assert.Contains("\"isBusy\":true", await ReceiveTextAsync(socket));

        _bridge.Busy = false;
        _bridge.RaiseStatusChanged();
        Assert.Contains("\"isBusy\":false", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_ServesTheStatusOnRequest()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"requestStatus"}""");

        Assert.Contains("GenerationStatus", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Attach_StagesTheUploadedBytes()
    {
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Post, "/webui/attach?name=report.pdf")
        {
            Content = new ByteArrayContent([1, 2, 3, 4, 5]),
        };
        request.Headers.Add("Cookie", $"automaton_webui={token}");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var staged = Assert.Single(_bridge.Attached);
        Assert.Equal("report.pdf", staged.Name);
        Assert.Equal(5, staged.Size);
    }

    [Fact]
    public async Task Attach_IsRefused_WhenUnauthenticated()
    {
        using var client = CreateClient();

        var response = await client.PostAsync("/webui/attach?name=x.png", new ByteArrayContent([1]));

        // An upload endpoint that took bytes from anyone would be a way to spend
        // the master's memory without ever signing in.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_bridge.Attached);
    }

    [Fact]
    public async Task Attach_RefusesSomethingLargerThanTheLimit()
    {
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var oversized = new ByteArrayContent(new byte[8]);
        oversized.Headers.ContentLength = 33L * 1024 * 1024;   // over the 32 MB cap

        var request = new HttpRequestMessage(HttpMethod.Post, "/webui/attach?name=huge.bin") { Content = oversized };
        request.Headers.Add("Cookie", $"automaton_webui={token}");

        var response = await client.SendAsync(request);

        // Refused on the declared length, before the body is read.
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(_bridge.Attached);
    }

    [Fact]
    public async Task Attach_ReportsWhyAnUploadWasRefused()
    {
        _bridge.RefuseAttachWith = "No chat is open. Pick one from the list first.";
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Post, "/webui/attach?name=x.png")
        {
            Content = new ByteArrayContent([1, 2, 3]),
        };
        request.Headers.Add("Cookie", $"automaton_webui={token}");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("No chat is open", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Attach_RejectsAGetRequest()
    {
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Get, "/webui/attach?name=x.png");
        request.Headers.Add("Cookie", $"automaton_webui={token}");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Socket_SendsStagedAttachmentsOnConnect()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await ReceiveTextAsync(socket);   // tree
        await ReceiveTextAsync(socket);   // models
        await ReceiveTextAsync(socket);   // effort
        await ReceiveTextAsync(socket);   // transcript

        Assert.Contains("AttachmentsUpdate", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Socket_RoutesAttachmentRemoval()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"removeAttachment","key":"a1"}""");
        await WaitUntilAsync(() => _bridge.RemovedAttachments.Count == 1);
        Assert.Equal("a1", _bridge.RemovedAttachments.Single());

        await SendTextAsync(socket, """{"type":"clearAttachments"}""");
        await WaitUntilAsync(() => _bridge.ClearAttachmentsCount == 1);
    }

    [Fact]
    public async Task Socket_DescribesWhichActionsANodeSupports()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"describeNode","key":"selection:thread:p1:t1"}""");
        var chat = await ReceiveTextAsync(socket);
        Assert.Contains("NodeActions", chat);
        Assert.Contains("\"canDelete\":true", chat);
        Assert.Contains("\"messageCount\":12", chat);

        // A grouping row offers nothing, so the browser shows no menu at all
        // rather than one where every entry is dead.
        await SendTextAsync(socket, """{"type":"describeNode","key":"selection:root:Projects"}""");
        var group = await ReceiveTextAsync(socket);
        Assert.Contains("\"canDelete\":false", group);
        Assert.Contains("\"canRename\":false", group);
    }

    [Fact]
    public async Task Socket_RoutesChatCreateRenameAndDelete()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"createChat","key":"selection:project:p1:Projects"}""");
        await WaitUntilAsync(() => _bridge.CreatedChats.Count == 1);

        await SendTextAsync(socket, """{"type":"renameChat","key":"selection:thread:p1:t1","text":"Renamed"}""");
        await WaitUntilAsync(() => _bridge.RenamedChats.Count == 1);
        Assert.Equal(("selection:thread:p1:t1", "Renamed"), _bridge.RenamedChats.Single());

        await SendTextAsync(socket, """{"type":"deleteChat","key":"selection:thread:p1:t1"}""");
        await WaitUntilAsync(() => _bridge.DeletedChats.Count == 1);
    }

    [Fact]
    public async Task Socket_ReportsWhenATreeActionFails()
    {
        _bridge.FailActionWith = "That chat is no longer in the list.";
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"deleteChat","key":"gone"}""");

        // Silence would look identical to a delete that worked.
        Assert.Contains("no longer in the list", await ReceiveTextAsync(socket));
        Assert.Empty(_bridge.DeletedChats);
    }

    [Fact]
    public async Task Socket_CyclesThinkingEffort()
    {
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"cycleEffort"}""");
        await WaitUntilAsync(() => _bridge.EffortCycles == 1);

        _bridge.RaiseEffortChanged();
        Assert.Contains("EffortUpdate", await ReceiveTextAsync(socket));
    }

    [Fact]
    public async Task Image_IsServedToAnApprovedBrowser()
    {
        _bridge.Images["shot1"] = [0x89, 0x50, 0x4E, 0x47];
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Get, "/webui/image/shot1");
        request.Headers.Add("Cookie", $"automaton_webui={token}");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Image_IsRefused_WhenUnauthenticated()
    {
        _bridge.Images["shot1"] = [1, 2, 3];
        using var client = CreateClient();

        // A screenshot of the operator's desktop must not be readable by anyone
        // who guesses an id.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/webui/image/shot1")).StatusCode);
    }

    [Fact]
    public async Task Image_IsFetchedFromTheOwningDevice_WhenNotHeldLocally()
    {
        // A screenshot taken on another device: the transcript names it, but the
        // bytes are only there if we go and ask for them.
        _bridge.RemoteImages["remote1"] = [9, 8, 7];
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Get, "/webui/image/remote1");
        request.Headers.Add("Cookie", $"automaton_webui={token}");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new byte[] { 9, 8, 7 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Single(_bridge.RemoteFetches);

        // Second view must not go back to the device - that is the whole point
        // of keeping what came back.
        var again = new HttpRequestMessage(HttpMethod.Get, "/webui/image/remote1");
        again.Headers.Add("Cookie", $"automaton_webui={token}");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(again)).StatusCode);
        Assert.Single(_bridge.RemoteFetches);
    }

    [Fact]
    public async Task Image_IsNotFound_ForAnIdNotInTheTranscript()
    {
        using var client = CreateClient();
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        var request = new HttpRequestMessage(HttpMethod.Get, "/webui/image/nope");
        request.Headers.Add("Cookie", $"automaton_webui={token}");

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Socket_SendsAPendingPermissionOnConnect()
    {
        _bridge.PermissionPending = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        for (int i = 0; i < 6; i++) await ReceiveTextAsync(socket);

        // A browser joining while consent is being waited on must see it, or the
        // conversation just appears to have stopped.
        var frame = await ReceiveTextAsync(socket);
        Assert.Contains("PermissionRequest", frame);
        Assert.Contains("\"show\":true", frame);
        Assert.Contains("computer_use", frame);
    }

    [Fact]
    public async Task Socket_AnswersAPermissionFromTheBrowser()
    {
        _bridge.PermissionPending = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"answerPermission","text":"allow"}""");
        await WaitUntilAsync(() => _bridge.PermissionAnswers.Count == 1);
        Assert.True(_bridge.PermissionAnswers.Single());
    }

    [Fact]
    public async Task Socket_TreatsAnythingButAllowAsDeny()
    {
        _bridge.PermissionPending = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        // A prompt must never be granted by a malformed or unexpected frame.
        await SendTextAsync(socket, """{"type":"answerPermission","text":"maybe"}""");
        await WaitUntilAsync(() => _bridge.PermissionAnswers.Count == 1);
        Assert.False(_bridge.PermissionAnswers.Single());
    }

    /// <summary>Consumes the frames sent on connect: tree, models, transcript, attachments, status.</summary>
    [Fact]
    public async Task Socket_SendsAPendingQuestionOnConnect()
    {
        _bridge.QuestionPending = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        for (int i = 0; i < 7; i++) await ReceiveTextAsync(socket);

        // A question blocks the turn just as consent does. A browser joining
        // while one is outstanding has to see it, or the chat looks hung.
        var frame = await ReceiveTextAsync(socket);
        Assert.Contains("QuestionRequest", frame);
        Assert.Contains("\"show\":true", frame);
        Assert.Contains("Which branch?", frame);
    }

    [Fact]
    public async Task Socket_AnswersAQuestionFromTheBrowser()
    {
        _bridge.QuestionPending = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        await SendTextAsync(socket, """{"type":"answerQuestion","text":"","options":["dev"]}""");
        await WaitUntilAsync(() => _bridge.QuestionAnswers.Count == 1);

        var answer = _bridge.QuestionAnswers.Single();
        Assert.Equal(["dev"], answer.Options);
        Assert.Equal(string.Empty, answer.Text);
    }

    [Fact]
    public async Task Socket_CarriesTypedQuestionAnswersWithNoOptions()
    {
        _bridge.QuestionPending = true;
        var token = _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

        using var socket = await ConnectAsync(token);
        await DrainOpeningFramesAsync(socket);

        // A question need not offer options at all, and a typed answer has to
        // survive the frame intact.
        await SendTextAsync(socket, """{"type":"answerQuestion","text":"neither, use a worktree"}""");
        await WaitUntilAsync(() => _bridge.QuestionAnswers.Count == 1);

        var answer = _bridge.QuestionAnswers.Single();
        Assert.Empty(answer.Options);
        Assert.Equal("neither, use a worktree", answer.Text);
    }

    private static async Task DrainOpeningFramesAsync(System.Net.WebSockets.WebSocket socket)
    {
        for (int i = 0; i < 8; i++)
        {
            await ReceiveTextAsync(socket);
        }
    }

    private async Task<System.Net.WebSockets.WebSocket> ConnectAsync(string token)
    {
        var client = _host.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers["Cookie"] = $"automaton_webui={token}";

        return await client.ConnectAsync(
            new Uri(_host.GetTestServer().BaseAddress, "/webui/ws"),
            CancellationToken.None);
    }

    private static async Task SendTextAsync(System.Net.WebSockets.WebSocket socket, string payload) =>
        await socket.SendAsync(
            System.Text.Encoding.UTF8.GetBytes(payload),
            System.Net.WebSockets.WebSocketMessageType.Text,
            endOfMessage: true,
            CancellationToken.None);

    private static async Task<string> ReceiveTextAsync(System.Net.WebSockets.WebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await socket.ReceiveAsync(buffer, timeout.Token);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    /// <summary>Polls a condition the server reaches on its own schedule.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "Condition was not reached before the timeout.");
    }

    private sealed class FakeChatBridge : IWebUiChatBridge
    {
        public List<string> Sent { get; } = [];
        public List<string> Selected { get; } = [];
        public List<string> SelectedModels { get; } = [];
        public int ClearCount { get; private set; }

        /// <summary>Stands in for "no chat open", where Clear must be refused.</summary>
        public bool NothingToClear { get; set; }

        /// <summary>Set to refuse the next send, as a master with no chat open would.</summary>
        public string? RefuseSendWith { get; set; }

        public event EventHandler? TranscriptChanged;
        public event EventHandler? TreeChanged;
        public event EventHandler? ModelsChanged;
        public event EventHandler? StatusChanged;
        public event EventHandler? AttachmentsChanged;
        public event EventHandler? EffortChanged;
        public event EventHandler? PermissionChanged;
        public event EventHandler? QuestionChanged;

        /// <summary>Whether a permission is currently being waited on.</summary>
        public bool PermissionPending { get; set; }
        public List<bool> PermissionAnswers { get; } = [];

        /// <summary>Whether a question is currently being waited on.</summary>
        public bool QuestionPending { get; set; }
        public List<(IReadOnlyList<string> Options, string Text)> QuestionAnswers { get; } = [];

        public List<(string Name, int Size)> Attached { get; } = [];
        public List<string> RemovedAttachments { get; } = [];
        public int ClearAttachmentsCount { get; private set; }
        public List<string> CreatedChats { get; } = [];
        public List<(string Key, string Name)> RenamedChats { get; } = [];
        public List<string> DeletedChats { get; } = [];

        /// <summary>Set to make the next tree action fail.</summary>
        public string? FailActionWith { get; set; }
        public int EffortCycles { get; private set; }

        /// <summary>Image bytes the transcript can reference, keyed by id.</summary>
        public Dictionary<string, byte[]> Images { get; } = [];

        /// <summary>Set to refuse the next upload, as a master with no chat open would.</summary>
        public string? RefuseAttachWith { get; set; }

        /// <summary>Stands in for a turn being in flight.</summary>
        public bool Busy { get; set; }

        public string BuildTranscriptJson() => """{"event":"TranscriptReset","messages":[]}""";

        public string BuildTreeJson() =>
            """{"event":"TreeUpdate","nodes":[{"key":"selection:root:Projects","label":"Projects","kind":"group","navigable":false,"children":[]}]}""";

        public Task<WebUiSendResult> SendAsync(string text)
        {
            if (RefuseSendWith is not null)
            {
                return Task.FromResult(WebUiSendResult.Rejected(RefuseSendWith));
            }

            Sent.Add(text);
            return Task.FromResult(WebUiSendResult.Ok());
        }

        public string BuildModelsJson() =>
            """{"event":"ModelsUpdate","canSelect":true,"models":[{"key":"default","label":"Default","isDefault":true,"selected":true},{"key":"local::qwen","label":"qwen","isDefault":false,"selected":false}]}""";

        public Task SelectNodeAsync(string key)
        {
            Selected.Add(key);
            return Task.CompletedTask;
        }

        public List<string> Opened { get; } = [];

        public Task OpenConversationAsync(string stateId)
        {
            Opened.Add(stateId);
            return Task.CompletedTask;
        }

        public string BuildStatusJson() =>
            Busy
                ? """{"event":"GenerationStatus","isBusy":true,"statusText":"Thinking"}"""
                : """{"event":"GenerationStatus","isBusy":false,"statusText":"Ready"}""";

        public Task SelectModelAsync(string key)
        {
            SelectedModels.Add(key);
            return Task.CompletedTask;
        }

        public void Stop() { }

        public string BuildAttachmentsJson() =>
            """{"event":"AttachmentsUpdate","items":[{"id":"a1","name":"notes.pdf","kind":"staged","size":2048,"error":null}]}""";

        public Task<WebUiAttachResult> AttachAsync(string fileName, byte[] bytes)
        {
            if (RefuseAttachWith is not null)
            {
                return Task.FromResult(WebUiAttachResult.Rejected(RefuseAttachWith));
            }

            Attached.Add((fileName, bytes.Length));
            return Task.FromResult(WebUiAttachResult.Ok());
        }

        public Task RemoveAttachmentAsync(string id)
        {
            RemovedAttachments.Add(id);
            return Task.CompletedTask;
        }

        public Task ClearAttachmentsAsync()
        {
            ClearAttachmentsCount++;
            return Task.CompletedTask;
        }

        public string BuildPermissionJson() =>
            PermissionPending
                ? """{"event":"PermissionRequest","show":true,"title":"Permission Request: computer_use","message":"DESKTOP-DEMO wants to control the desktop","details":"reason: take a screenshot"}"""
                : """{"event":"PermissionRequest","show":false,"title":"","message":"","details":""}""";

        public Task RespondToPermissionAsync(bool granted)
        {
            PermissionAnswers.Add(granted);
            PermissionPending = false;
            return Task.CompletedTask;
        }

        public string BuildQuestionJson() =>
            QuestionPending
                ? """{"event":"QuestionRequest","show":true,"title":"Question","message":"Which branch?","multiSelect":false,"options":[{"label":"dev","description":""}]}"""
                : """{"event":"QuestionRequest","show":false,"title":"Question","message":"","multiSelect":false,"options":[]}""";

        public Task AnswerQuestionAsync(IReadOnlyList<string> selectedOptions, string freeText)
        {
            QuestionAnswers.Add((selectedOptions, freeText));
            QuestionPending = false;
            return Task.CompletedTask;
        }

        public string BuildEffortJson() =>
            """{"event":"EffortUpdate","label":"Effort high","effort":"high","tooltip":"t","canChange":true}""";

        public Task CycleEffortAsync()
        {
            EffortCycles++;
            return Task.CompletedTask;
        }

        /// <summary>Ids the fake only produces after a "remote" round trip.</summary>
        public Dictionary<string, byte[]> RemoteImages { get; } = [];
        public List<string> RemoteFetches { get; } = [];

        public Task<WebUiImage?> GetTranscriptImageAsync(string id)
        {
            if (Images.TryGetValue(id, out var found))
            {
                return Task.FromResult<WebUiImage?>(new WebUiImage(found, "image/png"));
            }

            if (RemoteImages.TryGetValue(id, out var remote))
            {
                RemoteFetches.Add(id);
                Images[id] = remote;     // cached, as the real one saves to the store
                return Task.FromResult<WebUiImage?>(new WebUiImage(remote, "image/png"));
            }

            return Task.FromResult<WebUiImage?>(null);
        }

        public WebUiNodeActions DescribeNodeActions(string key) =>
            key.Contains("thread")
                ? new WebUiNodeActions("Develop", CanCreateChat: true, CanRename: true, CanDelete: true, MessageCount: 12)
                : new WebUiNodeActions("Projects", CanCreateChat: false, CanRename: false, CanDelete: false, MessageCount: 0);

        public Task<WebUiActionResult> CreateChatAsync(string key)
        {
            if (FailActionWith is not null) return Task.FromResult(WebUiActionResult.Failed(FailActionWith));
            CreatedChats.Add(key);
            return Task.FromResult(WebUiActionResult.Success());
        }

        public Task<WebUiActionResult> RenameChatAsync(string key, string newName)
        {
            if (FailActionWith is not null) return Task.FromResult(WebUiActionResult.Failed(FailActionWith));
            RenamedChats.Add((key, newName));
            return Task.FromResult(WebUiActionResult.Success());
        }

        public Task<WebUiActionResult> DeleteChatAsync(string key)
        {
            if (FailActionWith is not null) return Task.FromResult(WebUiActionResult.Failed(FailActionWith));
            DeletedChats.Add(key);
            return Task.FromResult(WebUiActionResult.Success());
        }

        public WebUiClearTarget DescribeClearTarget() =>
            NothingToClear
                ? new WebUiClearTarget(false, string.Empty, 0)
                : new WebUiClearTarget(true, "Develop", 12);

        public Task ClearChatAsync()
        {
            ClearCount++;
            return Task.CompletedTask;
        }

        public void RaiseChanged() => TranscriptChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseTreeChanged() => TreeChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseModelsChanged() => ModelsChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseStatusChanged() => StatusChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseAttachmentsChanged() => AttachmentsChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseEffortChanged() => EffortChanged?.Invoke(this, EventArgs.Empty);

        public void RaisePermissionChanged() => PermissionChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class InMemoryStore : IWebUiSessionStore
    {
        private readonly ConcurrentDictionary<string, WebUiSessionRecord> _records = new(StringComparer.Ordinal);

        public void Insert(WebUiSessionRecord record) => _records[record.TokenHash] = record;

        public WebUiSessionRecord? Find(string tokenHash) =>
            _records.TryGetValue(tokenHash, out var record) ? record : null;

        public void Touch(string tokenHash, DateTimeOffset seenAt)
        {
            if (_records.TryGetValue(tokenHash, out var record))
            {
                _records[tokenHash] = record with { LastSeenAt = seenAt };
            }
        }

        public void Delete(string tokenHash) => _records.TryRemove(tokenHash, out _);

        public IReadOnlyList<WebUiSessionRecord> List() => _records.Values.ToList();

        public int DeleteAll()
        {
            int count = _records.Count;
            _records.Clear();
            return count;
        }
    }
}
