using System.Reflection;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class RemoteAttachmentHostTests
{
    [Fact]
    public void Versioned_queue_inspection_keeps_metadata_without_retaining_file_payloads()
    {
        var payload = Convert.ToBase64String(new byte[4096]);
        var envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "sender", new SessionInputBody
        {
            StateId = "state", AttachmentProtocolVersion = 1, Attachments = [new() { FileName = "photo.png", Kind = ChatAttachmentKind.Image, Base64Data = payload }]
        });
        var describe = typeof(RemoteSessionService).GetMethod("DescribeQueueBody", BindingFlags.Static | BindingFlags.NonPublic)!;
        var summary = (string)describe.Invoke(null, [envelope.Body])!;
        Assert.Contains("photo.png", summary); Assert.DoesNotContain(payload, summary); Assert.DoesNotContain("base64Data", summary);
        var original = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "sender", new SessionInputBody { UserMessage = "Legacy" });
        Assert.Equal(original.Body.GetRawText(), describe.Invoke(null, [original.Body]));
    }

    [Fact]
    public async Task Actual_host_advertises_capabilities_and_refuses_invalid_opt_in_sends_before_runner_or_settings_write()
    {
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "attach-host", Guid.NewGuid().ToString("N"))).FullName;
        var id = "attachment-host-" + Guid.NewGuid().ToString("N");
        var persistence = new ConversationPersistenceService(id);
        Assert.True(await persistence.SaveStateAsync(new ConversationState { Directory = folder, Worktree = folder }));
        var revision = (await persistence.LoadStateAsync())!.Revision;
        var runner = new Runner(); var host = new RemoteSessionService(new DeviceIdentityService(), new Commands(), runner);
        var get = (Task<RemoteCommandResult>)typeof(RemoteSessionService).GetMethod("ExecuteConversationGetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host, [new SessionInputBody { StateId = id }])!;
        var transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>((await get).Output)!;
        Assert.Equal(1, transcript.AttachmentCapabilities!.Version); Assert.Equal(8, transcript.AttachmentCapabilities.MaxFiles);
        foreach (var input in new[]
        {
            new SessionInputBody { StateId = id, AttachmentProtocolVersion = 2, Attachments = [Text()] },
            new SessionInputBody { StateId = id, AttachmentProtocolVersion = 1, SelectedProviderKey = "changed", Attachments = [Text()] },
            new SessionInputBody { StateId = id, AttachmentProtocolVersion = 1, Attachments = [new() { FileName = "bad", Base64Data = "bad!" }] },
        })
        {
            input.SystemPrompt = "Must not save this on a refused send";
            var result = await Send(host, input); Assert.False(result.Success);
        }
        Assert.Equal(0, runner.Calls); Assert.Equal(revision, (await persistence.LoadStateAsync())!.Revision);
        Assert.False(Directory.Exists(Path.Combine(folder, ".automaton")));
        var accepted = await Send(host, new() { StateId = id, AttachmentProtocolVersion = 1, Attachments = [Text()] });
        Assert.True(accepted.Success); Assert.Equal(1, runner.Calls); Assert.Equal("α😀", runner.Attachments![0].TextContent);
    }

    [Fact]
    public async Task Unversioned_existing_sends_keep_their_contract_and_cancelled_versioned_sends_do_not_reach_runner()
    {
        var id = "attachment-host-" + Guid.NewGuid().ToString("N");
        var persistence = new ConversationPersistenceService(id);
        Assert.True(await persistence.SaveStateAsync(new ConversationState { Directory = CliTestEnvironment.HomeDirectory, Worktree = CliTestEnvironment.HomeDirectory }));
        var runner = new Runner(); var host = new RemoteSessionService(new DeviceIdentityService(), new Commands(), runner);
        // Legacy attachments can contain metadata-only/error chips. The new opt-in validator does not reinterpret them.
        Assert.True((await Send(host, new() { StateId = id, UserMessage = "Legacy", Attachments = [new() { Error = "Old missing file" }] })).Success);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(host, new() { StateId = id, AttachmentProtocolVersion = 1, Attachments = [Text()] }, stop.Token));
        var wrongKind = (Task<RemoteCommandResult>)typeof(RemoteSessionService).GetMethod("ExecuteConversationSendAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host, [new SessionInputBody { StateId = id, UserMessage = "Must not lose attachments", AttachmentProtocolVersion = 1, Attachments = [Text()] }, default(CancellationToken)])!;
        Assert.False((await wrongKind).Success);
        Assert.Equal(1, runner.Calls);
    }

    private static ChatAttachment Text() => new() { FileName = "notes.md", Kind = ChatAttachmentKind.Text, TextContent = "α😀", ByteSize = 6 };
    private static Task<RemoteCommandResult> Send(RemoteSessionService host, SessionInputBody input, CancellationToken token = default)
        => (Task<RemoteCommandResult>)typeof(RemoteSessionService).GetMethod("ExecuteConversationSendStreamingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host, [input, null, null, null, null, null, token])!;
    private sealed class Commands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected text command");
    }
    private sealed class Runner : IRemoteConversationService
    {
        internal int Calls;
        internal IReadOnlyList<ChatAttachment>? Attachments;
        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory,
            string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
            Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
            string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Calls++; Attachments = attachments;
            return Task.FromResult(new RemoteConversationTranscript { StateId = stateId, Directory = fallbackWorkingDirectory });
        }
        public void ClearConversation(string stateId) => throw new NotSupportedException();
    }
}
