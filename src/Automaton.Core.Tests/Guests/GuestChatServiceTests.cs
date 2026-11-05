using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Guests;

/// <summary>Running a guest's turn: what reaches the runner, what is refused, and who may stop what.</summary>
public sealed class GuestChatServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-guest-chat-tests", Guid.NewGuid().ToString("N"));
    private readonly string _stateId = "guest-chat-" + Guid.NewGuid().ToString("N");
    private readonly GuestInviteService _invites;
    private readonly GuestRunner _runner = new();
    private readonly List<Message> _saved = new();
    private readonly GuestChatService _chats;

    public GuestChatServiceTests()
    {
        _invites = new GuestInviteService(new ConfigDatabaseGuestInviteStore(new ConfigDatabase(Path.Combine(_directory, "config.db"))));
        _chats = new GuestChatService(_invites, () => _runner, _ => Task.FromResult<IReadOnlyList<Message>?>(_saved.ToList()));
    }

    public void Dispose()
    {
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

    private GuestInviteRecord Joined(string name = "Alice")
    {
        var created = _invites.Create(_stateId, "Chat", name, false, null);
        var claim = _invites.Claim(created.Token, null);
        return claim.Invite!;
    }

    [Fact]
    public async Task A_guest_message_reaches_the_runner_as_a_guest_turn()
    {
        var invite = Joined();
        var changed = new TaskCompletionSource();
        _chats.ChatChanged += stateId => { if (stateId == _stateId) changed.TrySetResult(); };

        var result = _chats.Send(invite, "  hello there  ");

        Assert.True(result.Accepted);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var call = Assert.Single(_runner.Calls);
        Assert.Equal(_stateId, call.StateId);
        Assert.Equal("hello there", call.Message);
        Assert.Equal(new GuestTurn(invite.Id, "Alice"), call.Guest);
        Assert.False(_chats.IsBusy(_stateId));
    }

    [Fact]
    public async Task A_busy_chat_refuses_a_second_message()
    {
        var invite = Joined();
        _runner.Hold = new TaskCompletionSource();

        Assert.True(_chats.Send(invite, "first").Accepted);
        await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = _chats.Send(invite, "second");

        Assert.False(second.Accepted);
        Assert.Contains("still answering", second.Reason);
        Assert.True(_chats.IsBusy(_stateId));
        Assert.True(_chats.IsGuestTurnRunning(_stateId, invite.Id));
        _runner.Hold.SetResult();
    }

    [Fact]
    public void Empty_too_long_and_revoked_messages_are_refused_before_the_runner()
    {
        var invite = Joined();

        Assert.False(_chats.Send(invite, "   ").Accepted);
        Assert.False(_chats.Send(invite, new string('x', GuestChatService.MaxMessageLength + 1)).Accepted);
        _invites.Revoke(invite.Id);
        var revoked = _chats.Send(invite, "hello");

        Assert.False(revoked.Accepted);
        Assert.Equal("This invite has ended.", revoked.Reason);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task A_guest_can_stop_their_own_turn_but_not_another_guests()
    {
        var alice = Joined("Alice");
        var bob = Joined("Bob");
        _runner.Hold = new TaskCompletionSource();
        var done = new TaskCompletionSource();
        _chats.BusyChanged += stateId => { if (stateId == _stateId && !_chats.IsBusy(_stateId)) done.TrySetResult(); };

        Assert.True(_chats.Send(alice, "long question").Accepted);
        await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(_chats.Stop(bob));
        Assert.True(_chats.Stop(alice));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(_runner.WasCancelled);
    }

    [Fact]
    public async Task Work_elsewhere_in_the_chat_makes_it_busy_for_guests()
    {
        var invite = Joined();
        var busy = new TaskCompletionSource();
        _chats.BusyChanged += stateId => { if (stateId == _stateId && _chats.IsBusy(_stateId)) busy.TrySetResult(); };

        SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(_stateId, true, "LLM busy"));
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var refused = _chats.Send(invite, "hello");
        SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(_stateId, false, "Ready"));

        Assert.False(refused.Accepted);
        Assert.False(_chats.IsBusy(_stateId));
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task A_failed_turn_tells_the_guest()
    {
        var invite = Joined();
        _runner.Fail = true;
        var failed = new TaskCompletionSource<string>();
        _chats.TurnFailed += (stateId, message) => { if (stateId == _stateId) failed.TrySetResult(message); };

        _chats.Send(invite, "hello");

        Assert.Contains("could not answer", await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Live_text_follows_the_reply_without_its_thinking()
    {
        var invite = Joined();
        _runner.Deltas = ["<think>hmm", "</think>Hel", "lo"];
        var seen = new List<string>();
        var done = new TaskCompletionSource();
        _chats.LiveText += (stateId, text) => { if (stateId == _stateId) lock (seen) seen.Add(text); };
        _chats.ChatChanged += stateId => { if (stateId == _stateId) done.TrySetResult(); };

        _chats.Send(invite, "hello");
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("Hello", seen.Last());
        Assert.DoesNotContain(seen, text => text.Contains("hmm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_transcript_is_built_for_the_guest_asking()
    {
        var invite = Joined();
        _saved.Add(new Message { Id = "1", Role = "user", Content = "[Guest Alice] hi" });
        _saved.Add(new Message { Id = "2", Role = "assistant", Content = "Hello Alice" });

        var entries = await _chats.LoadTranscriptAsync(invite);

        Assert.Equal(new[] { "you", "assistant" }, entries.Select(e => e.Who));
    }

    private sealed class GuestRunner : IRemoteConversationService
    {
        public sealed record Call(string StateId, string Message, GuestTurn Guest);

        private readonly List<Call> _calls = new();

        public TaskCompletionSource? Hold { get; set; }

        public TaskCompletionSource Started { get; } = new();

        public bool Fail { get; set; }

        public bool WasCancelled { get; private set; }

        public string[] Deltas { get; set; } = [];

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

        public async Task<RemoteConversationTranscript> SendGuestMessageAsync(
            string stateId, string displayName, string fallbackWorkingDirectory, GuestTurn guest, string guestMessage,
            Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
            CancellationToken cancellationToken = default)
        {
            lock (_calls)
            {
                _calls.Add(new Call(stateId, guestMessage, guest));
            }

            Started.TrySetResult();
            foreach (var delta in Deltas)
            {
                onTextDelta?.Invoke(delta);
            }

            if (Fail)
            {
                throw new InvalidOperationException("provider down");
            }

            if (Hold != null)
            {
                try
                {
                    await Hold.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    WasCancelled = true;
                    throw;
                }
            }

            return new RemoteConversationTranscript { StateId = stateId };
        }

        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("A guest turn must not go through the owner's send.");

        public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
            Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, Func<PermissionRequest, Task>? askPermission = null,
            Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null,
            IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("A guest turn must not go through the owner's send.");

        public void ClearConversation(string stateId)
        {
        }
    }
}
