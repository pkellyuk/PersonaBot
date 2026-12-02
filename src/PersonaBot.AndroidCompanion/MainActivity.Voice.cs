using Android;
using Android.Content.PM;
using Android.Views;
using Android.Widget;
using Markdig;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private const int MicrophonePermissionRequest = 3;
    private TaskCompletionSource<bool>? _microphonePermission;

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == ReplyNotificationPermission)
        {
            OnReplyNotificationPermissionResult(grantResults);
            return;
        }
        if (requestCode == DemoNotificationPermission)
        {
            if (grantResults is [Permission.Granted]) SendDemoNotification();
            return;
        }
        if (requestCode != MicrophonePermissionRequest) return;
        var waiting = _microphonePermission;
        _microphonePermission = null;
        waiting?.TrySetResult(grantResults.Length > 0 && grantResults[0] == Permission.Granted);
    }

    private async Task<bool> AskForMicrophoneAsync(CancellationToken token)
    {
        if (CheckSelfPermission(Manifest.Permission.RecordAudio) == Permission.Granted) return true;
        var waiting = _microphonePermission;
        if (waiting == null)
        {
            _microphonePermission = waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RequestPermissions([Manifest.Permission.RecordAudio], MicrophonePermissionRequest);
        }
        return await waiting.Task.WaitAsync(token);
    }

    private void UseChatVoice(ICompanionClient client, CompanionChat chat, EditText composer, Button mic, Button live,
        TextView voiceStatus, CancellationToken page)
    {
        CancellationTokenSource? operation = null;
        bool handsFree = false;
        mic.Click += (_, _) =>
        {
            if (operation != null) { if (!handsFree) operation.Cancel(); return; }
            _ = RunAsync(isLive: false);
        };
        live.Click += (_, _) =>
        {
            if (operation != null) { if (handsFree) operation.Cancel(); return; }
            _ = RunAsync(isLive: true);
        };

        void ShowVoiceState(string text)
        {
            voiceStatus.Text = text;
            voiceStatus.Visibility = text.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        }

        async Task RunAsync(bool isLive)
        {
            if (page.IsCancellationRequested) return;
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(page);
            var token = scope.Token;
            operation = scope;
            handsFree = isLive;
            mic.Enabled = !isLive;
            live.Enabled = isLive;
            if (isLive)
            {
                live.Text = Loc.Text("End");
                live.ContentDescription = Loc.Text("End live voice");
            }
            else mic.ContentDescription = Loc.Text("Cancel dictation");
            HideKeyboard(composer);
            ShowVoiceState(Loc.Text("Opening microphone…"));
            var final = "";
            using var speech = new PhoneSpeech(this);
            try
            {
                if (!await AskForMicrophoneAsync(token))
                {
                    final = Loc.Text("Allow microphone access to use voice.");
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (!isLive)
                {
                    ShowVoiceState(Loc.Text("Listening for your message…"));
                    var words = await speech.ListenAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (words.Length == 0) { final = Loc.Text("No speech heard."); return; }
                    var draft = composer.Text ?? "";
                    var start = Math.Clamp(Math.Min(composer.SelectionStart, composer.SelectionEnd), 0, draft.Length);
                    var end = Math.Clamp(Math.Max(composer.SelectionStart, composer.SelectionEnd), start, draft.Length);
                    var insertion = (start > 0 && !char.IsWhiteSpace(draft[start - 1]) ? " " : "") + words;
                    composer.Text = draft[..start] + insertion + (end < draft.Length && !char.IsWhiteSpace(draft[end]) ? " " : "") + draft[end..];
                    composer.SetSelection(start + insertion.Length);
                    return;
                }

                var quietTurns = 0;
                while (!token.IsCancellationRequested)
                {
                    var before = await ReadVoiceHistoryAsync(client, chat.Key, token);
                    if (before.RunStatus != null || before.Queue is { Count: > 0 })
                    {
                        final = Loc.Text("Live voice needs an idle chat. Finish or stop the current work first.");
                        return;
                    }
                    ShowVoiceState(Loc.Text("Live voice · Listening"));
                    var words = await speech.ListenAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (words.Length == 0)
                    {
                        if (++quietTurns == 3) { final = Loc.Text("Live voice ended after silence."); return; }
                        await Task.Delay(700, token);
                        continue;
                    }
                    quietTurns = 0;
                    if (words.Length > 4_000)
                    {
                        final = Loc.Text("That message was too long. Start live voice and try a shorter turn.");
                        return;
                    }
                    // Check again after listening in case a run started on another device.
                    before = await ReadVoiceHistoryAsync(client, chat.Key, token);
                    if (before.RunStatus != null || before.Queue is { Count: > 0 })
                    {
                        final = Loc.Text("The chat started working while you were speaking.");
                        return;
                    }
                    ShowVoiceState(Loc.Text("Live voice · Waiting for the bot"));
                    var reply = await client.RequestAsync(new("send", chat.Key, Text: words, MessageId: Guid.NewGuid(), FromVoice: true), token);
                    if (reply.Error is { } error) throw new InvalidOperationException(error);
                    var answer = await WaitForVoiceReplyAsync(client, chat.Key, words, before.Messages?.LastOrDefault()?.Time, token);
                    if (answer is not { } turn || string.IsNullOrWhiteSpace(turn.Message.Text))
                    {
                        final = Loc.Text("No spoken reply arrived. Check the chat for progress.");
                        return;
                    }
                    var spoken = turn.HumanSpeech
                        ? await ReadHumanSpeechAsync(client, chat.Key, turn.Message, token)
                        : Markdown.ToPlainText(turn.Message.Text, ChatMarkdown);
                    if (string.IsNullOrWhiteSpace(spoken)) continue;
                    ShowVoiceState(Loc.Text("Live voice · Speaking"));
                    await speech.SpeakAsync(spoken, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (InvalidOperationException error) { final = error.Message; }
            catch (Exception error) when (IsConnectionFailure(error) || error is Java.Lang.Exception)
            {
                final = Loc.Text("Voice stopped. Check the phone’s speech service and its connection to the PC.");
            }
            finally
            {
                operation = null;
                if (!page.IsCancellationRequested)
                {
                    mic.Enabled = live.Enabled = true;
                    mic.ContentDescription = Loc.Text("Dictate one message");
                    live.Text = Loc.Text("Live");
                    live.ContentDescription = Loc.Text("Start live voice");
                    ShowVoiceState(final);
                }
            }
        }
    }

    private static async Task<CompanionReply> ReadVoiceHistoryAsync(ICompanionClient client, CompanionChatKey chat, CancellationToken token)
    {
        var reply = await client.RequestAsync(new("history", chat), token);
        if (reply.Error is { } error) throw new InvalidOperationException(error);
        return reply;
    }

    private static async Task<string?> ReadHumanSpeechAsync(ICompanionClient client, CompanionChatKey chat,
        CompanionMessage message, CancellationToken token)
    {
        try
        {
            var reply = await client.RequestAsync(new("spoken-reply", chat, MessageTime: message.Time), token);
            if (reply.Error == null && ReplySpeechText.FirstSafeSentence(reply.SpokenReply, modelOutput: true) is { } spoken)
                return spoken;
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            token.ThrowIfCancellationRequested();
        }
        return ReplySpeechText.FirstSafeSentence(message.Text);
    }

    private static async Task<(CompanionMessage Message, bool HumanSpeech)?> WaitForVoiceReplyAsync(ICompanionClient client, CompanionChatKey chat,
        string text, DateTimeOffset? previous, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        DateTimeOffset? sentAt = null;
        CompanionMessage? answer = null;
        var failed = false;
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                var result = await ReadVoiceHistoryAsync(client, chat, deadline.Token);
                if (result.Messages is { } messages)
                {
                    sentAt ??= messages.FirstOrDefault(message => (previous == null || message.Time > previous) &&
                        message.Role == "You" && message.Text == text)?.Time;
                    if (sentAt != null)
                    {
                        var turn = messages.Where(message => message.Time > sentAt).ToArray();
                        if (turn.Any(message => message.Role == "You")) return null;
                        answer = turn.LastOrDefault(message => message.Role == "PersonaBot") ?? answer;
                        failed |= turn.Any(message => message.Role == "Error");
                        if (result.RunStatus == null)
                        {
                            if (failed) throw new InvalidOperationException(Loc.Text("The bot reported an error. See the chat."));
                            return answer == null ? null : (answer, result.HumanSpeech);
                        }
                    }
                }
                if (result.RunStatus is "Paused" or "Stopping") return null;
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return null;
    }
}
