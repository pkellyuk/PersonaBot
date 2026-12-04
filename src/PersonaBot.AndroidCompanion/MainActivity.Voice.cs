using System.Text.RegularExpressions;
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
        Action? interrupt = null;
        mic.Click += (_, _) =>
        {
            if (operation != null)
            {
                if (handsFree) interrupt?.Invoke();
                else operation.Cancel();
                return;
            }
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

        void SetInterrupt(Action? action)
        {
            interrupt = action;
            if (page.IsCancellationRequested) return;
            mic.Enabled = action != null;
            mic.ContentDescription = action == null ? Loc.Text("Dictate one message") : Loc.Text("Interrupt reply");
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

                var before = await ReadVoiceHistoryAsync(client, chat.Key, token);
                if (before.RunStatus is not (null or "Stopping"))
                {
                    ShowVoiceState(Loc.Text("Stopping…"));
                    await StopVoiceTurnAsync(client, chat.Key, token);
                }

                var quietTurns = 0;
                ShowVoiceState(Loc.Text("Live voice · Listening"));
                var nextWords = await speech.ListenAsync(token);
                while (!token.IsCancellationRequested)
                {
                    if (nextWords.Length == 0)
                    {
                        if (++quietTurns == 3) { final = Loc.Text("Live voice ended after silence."); return; }
                        await Task.Delay(200, token);
                        nextWords = await speech.ListenAsync(token);
                        continue;
                    }
                    quietTurns = 0;
                    if (nextWords.Length > 4_000)
                    {
                        final = Loc.Text("That message was too long. Start live voice and try a shorter turn.");
                        return;
                    }
                    ShowVoiceState(Loc.Text("Live voice · Waiting for the bot"));
                    before = await TakeVoiceFloorAsync(client, chat.Key, token);
                    var reply = await client.RequestAsync(new("send", chat.Key, Text: nextWords, MessageId: Guid.NewGuid(), FromVoice: true), token);
                    if (reply.Error is { } error) throw new InvalidOperationException(error);
                    nextWords = await ListenThroughReplyAsync(speech, nextWords, before.Messages?.LastOrDefault()?.Time, token);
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

        async Task<string> ListenThroughReplyAsync(PhoneSpeech speech, string words, DateTimeOffset? previous, CancellationToken token)
        {
            using var captureScope = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var replyScope = CancellationTokenSource.CreateLinkedTokenSource(token);
            var interrupted = false;
            var waitingForBot = true;
            string? playbackText = null;
            var response = PlayReplyAsync();
            if (!response.IsCompleted) SetInterrupt(Interrupt);
            var capture = CaptureAsync();
            try
            {
                var completed = await Task.WhenAny(response, capture);
                await completed;
                var nextTurn = await capture;
                await response;
                return interrupted && NormalizeSpeech(nextTurn) is ("stop" or "wait" or "hang on") ? "" : nextTurn;
            }
            finally
            {
                captureScope.Cancel();
                replyScope.Cancel();
                try { await Task.WhenAll(response, capture); }
                catch (Exception) { } // The first failure was already propagated above.
                SetInterrupt(null);
            }

            void Interrupt()
            {
                if (response.IsCompleted || replyScope.IsCancellationRequested) return;
                interrupted = true;
                replyScope.Cancel();
                SetInterrupt(null);
                ShowVoiceState(Loc.Text("Live voice · Listening"));
            }

            async Task<string> CaptureAsync()
            {
                while (true)
                {
                    bool IsUserSpeech(string text)
                    {
                        var normalized = NormalizeSpeech(text);
                        // The phone's recognizer can hear its own speaker. Ignore matches even if playback just ended.
                        return normalized.Length != 0 &&
                            (playbackText == null || !playbackText.Contains($" {normalized} ", StringComparison.Ordinal));
                    }

                    var heard = await speech.ListenAsync(captureScope.Token, partial =>
                    {
                        if (IsUserSpeech(partial)) Interrupt();
                    });
                    if (IsUserSpeech(heard))
                    {
                        Interrupt();
                        return heard;
                    }
                    if (response.IsCompleted || interrupted) return "";
                    await Task.Delay(200, captureScope.Token);
                }
            }

            async Task PlayReplyAsync()
            {
                try
                {
                    var answer = await WaitForVoiceReplyAsync(client, chat.Key, words, previous, replyScope.Token);
                    waitingForBot = false;
                    if (answer is not { } turn || string.IsNullOrWhiteSpace(turn.Message.Text))
                        throw new InvalidOperationException(Loc.Text("No spoken reply arrived. Check the chat for progress."));
                    var spoken = turn.HumanSpeech
                        ? await ReadHumanSpeechAsync(client, chat.Key, turn.Message, replyScope.Token)
                        : Markdown.ToPlainText(turn.Message.Text, ChatMarkdown);
                    if (string.IsNullOrWhiteSpace(spoken)) return;
                    playbackText = $" {NormalizeSpeech(spoken)} ";
                    ShowVoiceState(Loc.Text("Live voice · Speaking"));
                    await speech.SpeakAsync(spoken, replyScope.Token);
                }
                catch (OperationCanceledException) when (interrupted && !token.IsCancellationRequested)
                {
                    if (waitingForBot) await StopVoiceTurnAsync(client, chat.Key, token);
                }
                finally
                {
                    SetInterrupt(null);
                    if (!token.IsCancellationRequested) ShowVoiceState(Loc.Text("Live voice · Listening"));
                }
            }
        }
    }

    private static string NormalizeSpeech(string text) =>
        Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{M}\p{N}]+", " ").Trim();

    private static async Task StopVoiceTurnAsync(ICompanionClient client, CompanionChatKey chat, CancellationToken token)
    {
        var reply = await client.RequestAsync(new("stop", chat), token);
        if (reply.Error is { } error) throw new InvalidOperationException(error);
    }

    private static async Task<CompanionReply> TakeVoiceFloorAsync(ICompanionClient client, CompanionChatKey chat, CancellationToken token)
    {
        var history = await ReadVoiceHistoryAsync(client, chat, token);
        if (history.RunStatus == null) return history;
        if (history.RunStatus != "Stopping") await StopVoiceTurnAsync(client, chat, token);
        // Stop is cooperative. Sending while the run winds down would put the voice message in the queue.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            do
            {
                await Task.Delay(500, deadline.Token);
                history = await ReadVoiceHistoryAsync(client, chat, deadline.Token);
            }
            while (history.RunStatus != null);
            return history;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(Loc.Text("The previous turn is still stopping. Try Live again in a moment."));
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
                        var turn = messages.Where(message => message.Time > sentAt)
                            .TakeWhile(message => message.Role != "You").ToArray();
                        answer = turn.LastOrDefault(message => message.Role == "PersonaBot") ?? answer;
                        failed |= turn.Any(message => message.Role == "Error");
                        if (result.RunStatus == null || messages.Any(message => message.Time > sentAt && message.Role == "You"))
                        {
                            if (failed) throw new InvalidOperationException(Loc.Text("The bot reported an error. See the chat."));
                            return answer == null ? null : (answer, result.HumanSpeech);
                        }
                    }
                }
                if (result.RunStatus is "Paused" or "Stopping") return null;
                await Task.Delay(750, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return null;
    }
}
