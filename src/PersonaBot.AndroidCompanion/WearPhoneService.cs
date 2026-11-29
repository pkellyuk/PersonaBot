using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Gms.Wearable;
using Android.Graphics;
using Android.Runtime;
using Markdig;
using GoogleTask = Android.Gms.Tasks.Task;
using GoogleTaskCompletionSource = Android.Gms.Tasks.TaskCompletionSource;

namespace PersonaBot;

[Service(Exported = true)]
[IntentFilter(["com.google.android.gms.wearable.REQUEST_RECEIVED"],
    DataScheme = "wear", DataHost = "*", DataPath = WearLink.Path)]
public sealed class WearPhoneService : WearableListenerService
{
    private static readonly SemaphoreSlim SendGate = new(1);
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();

    public override GoogleTask? OnRequest(string? nodeId, string? path, byte[]? request)
    {
        if (path != WearLink.Path || request == null || WearLink.IsWatch(this))
            return null;

        var completion = new GoogleTaskCompletionSource();
        _ = RespondAsync(completion, request);
        return completion.Task;
    }

    private async Task RespondAsync(GoogleTaskCompletionSource completion, byte[] bytes)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        WearReply reply;
        try { reply = await HandleAsync(WearLink.Decode<WearRequest>(bytes), deadline.Token).ConfigureAwait(false); }
        catch (InvalidOperationException error) { reply = new(Error: Limit(error.Message, 500)); }
        catch (Exception error) when (error is JsonException or ArgumentException or IOException or SocketException
            or AuthenticationException or HttpRequestException or FormatException or OperationCanceledException
            or System.Security.Cryptography.CryptographicException or Java.Lang.Exception)
        {
            reply = new(Error: "The phone could not complete the request. Check PersonaBot’s PC connection.");
        }
        using var result = new JavaArray<byte>(JNIEnv.NewArray(WearLink.Encode(reply)), JniHandleOwnership.TransferLocalRef);
        completion.TrySetResult(result);
    }

    private async Task<WearReply> HandleAsync(WearRequest request, CancellationToken token)
    {
        using var preferences = GetSharedPreferences("companion", FileCreationMode.Private)!;
        var pc = PcPairingPreferences.Read(preferences).Active
            ?? throw new InvalidOperationException("Pair PersonaBot with a PC on your phone first.");
        var key = ReadSelectedChat(preferences, pc.Id)
            ?? throw new InvalidOperationException("Open the chat you want to use in PersonaBot on your phone.");
        var route = new WearRoute(pc.Id, key);
        if (request.Action != "context" && request.Route != route)
            throw new InvalidOperationException("The selected PC or chat changed. Start again from the watch.");

        var vault = new Android.AndroidKeyStore();
        var client = new CompanionClient(vault.Unprotect(pc.Device), pc.ReadDirectory(vault));
        switch (request.Action)
        {
            case "context":
                var overview = await RequestAsync(client, new("overview"), token).ConfigureAwait(false);
                var chat = overview.Chats?.FirstOrDefault(chat => chat.Key == key)
                    ?? throw new InvalidOperationException("Open an available chat on your phone first.");
                return new(Target: new(route, Limit(pc.Name ?? overview.Pc ?? "Paired PC", 100),
                    Limit(chat.Persona, 100), Limit(chat.Title, 120), Limit(chat.Colour, 32)));
            case "shot":
                await foreach (var frame in client.FramesAsync(new("screen", key, key.MachineId), token).ConfigureAwait(false))
                {
                    RequireCurrent(preferences, route);
                    return new(Jpeg: ResizeShot(frame));
                }
                throw new InvalidOperationException("Open a running VM display on the PC for a screenshot.");
            case "send" when request.MessageId is { } id && id != Guid.Empty &&
                             request.Text is { Length: > 0 and <= 4000 } text && !string.IsNullOrWhiteSpace(text):
                await SendGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var before = await RequestAsync(client, new("history", key), token).ConfigureAwait(false);
                    if (before.RunStatus != null || before.Queue is { Count: > 0 })
                        throw new InvalidOperationException("The chat is already working. Try again when it finishes.");
                    RequireCurrent(preferences, route);
                    var trimmed = text.Trim();
                    await RequestAsync(client, new("send", key, Text: trimmed, MessageId: id, FromVoice: true), token)
                        .ConfigureAwait(false);
                    return new(Turn: new(trimmed, before.Messages?.LastOrDefault()?.Time));
                }
                finally { SendGate.Release(); }
            case "reply" when request.Turn is { Text.Length: > 0 and <= 4000 } turn:
                var history = await RequestAsync(client, new("history", key), token).ConfigureAwait(false);
                RequireCurrent(preferences, route);
                return await ReadReplyAsync(client, key, turn, history, token).ConfigureAwait(false);
            default:
                return new(Error: "The watch sent an unsupported request.");
        }
    }

    private static CompanionChatKey? ReadSelectedChat(ISharedPreferences preferences, string pc)
    {
        var value = preferences.GetString(SavedPcPairings.ChatPreference(pc, "last-open-chat"), null);
        return value == null ? null : JsonSerializer.Deserialize<CompanionChatKey>(value);
    }

    private static void RequireCurrent(ISharedPreferences preferences, WearRoute route)
    {
        if (PcPairingPreferences.Read(preferences).ActiveId != route.Pc || ReadSelectedChat(preferences, route.Pc) != route.Chat)
            throw new InvalidOperationException("The selected PC or chat changed. Start again from the watch.");
    }

    private static async Task<CompanionReply> RequestAsync(CompanionClient client, CompanionRequest request, CancellationToken token)
    {
        var reply = await client.RequestAsync(request, token).ConfigureAwait(false);
        if (reply.Error is { } error) throw new InvalidOperationException(error);
        return reply;
    }

    private static async Task<WearReply> ReadReplyAsync(CompanionClient client, CompanionChatKey key,
        WearTurn turn, CompanionReply history, CancellationToken token)
    {
        if (history.RunStatus is "Paused" or "Stopping") return new(Error: "The chat paused or stopped.");
        if (history.Messages is not { } messages) return new(Pending: true);
        var sent = messages.FirstOrDefault(message => message.Role == "You" && message.Text == turn.Text &&
            (turn.Previous == null || message.Time > turn.Previous));
        if (sent == null) return new(Pending: true);
        var after = messages.Where(message => message.Time > sent.Time).ToArray();
        if (after.Any(message => message.Role == "You"))
            return new(Error: "Another message arrived in this chat. Read the replies on your phone.");
        if (history.RunStatus != null) return new(Pending: true);
        if (after.Any(message => message.Role == "Error")) return new(Error: "The bot reported an error. See the chat on your phone.");
        if (after.LastOrDefault(message => message.Role == "PersonaBot") is not { } answer) return new(Pending: true);

        var plain = Limit(Markdown.ToPlainText(answer.Text, MarkdownPipeline).Trim(), 1200);
        var spoken = ReplySpeechText.FirstSafeSentence(answer.Text);
        if (history.HumanSpeech)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(6));
                var voice = await client.RequestAsync(new("spoken-reply", key, MessageTime: answer.Time), deadline.Token)
                    .ConfigureAwait(false);
                if (voice.Error == null) spoken = ReplySpeechText.FirstSafeSentence(voice.SpokenReply, modelOutput: true) ?? spoken;
            }
            catch (Exception error) when (error is IOException or SocketException or AuthenticationException
                or HttpRequestException or JsonException || error is OperationCanceledException && !token.IsCancellationRequested) { }
        }
        return new(Text: plain, Spoken: spoken ?? "The reply is in your chat.");
    }

    private static string Limit(string text, int maximum) =>
        text.Length <= maximum ? text : text[..(maximum - 1)] + "…";

    private static byte[] ResizeShot(byte[] frame)
    {
        using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(frame, 0, frame.Length, options)?.Dispose();
        var largest = Math.Max(options.OutWidth, options.OutHeight);
        if (largest <= 0) throw new InvalidDataException("The PC returned an invalid screenshot.");
        var sample = 1;
        while (largest / sample > 960) sample *= 2;
        options.InJustDecodeBounds = false;
        options.InSampleSize = sample;
        using var bitmap = BitmapFactory.DecodeByteArray(frame, 0, frame.Length, options)
            ?? throw new InvalidDataException("The PC returned an invalid screenshot.");
        var ratio = Math.Min(1, 480f / Math.Max(bitmap.Width, bitmap.Height));
        var scaled = Bitmap.CreateScaledBitmap(bitmap, Math.Max(1, (int)(bitmap.Width * ratio)),
            Math.Max(1, (int)(bitmap.Height * ratio)), true);
        try
        {
            using var result = new MemoryStream();
            for (var quality = 82; quality >= 32; quality -= 10)
            {
                result.SetLength(0);
                if (scaled.Compress(Bitmap.CompressFormat.Jpeg!, quality, result) && result.Length <= 46_000)
                    return result.ToArray();
            }
            throw new IOException("Could not fit the screenshot on the watch.");
        }
        finally { if (!ReferenceEquals(bitmap, scaled)) scaled.Dispose(); }
    }
}
