using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Gms.Extensions;
using Android.Gms.Wearable;
using Android.Runtime;

namespace PersonaBot;

internal sealed record WearRoute(string Pc, CompanionChatKey Chat);
internal sealed record WearTarget(WearRoute Route, string PcName, string Persona, string Title, string Colour);
internal sealed record WearTurn(string Text, DateTimeOffset? Previous);
internal sealed record WearRequest(string Action, WearRoute? Route = null, Guid? MessageId = null,
    string? Text = null, WearTurn? Turn = null);
internal sealed record WearReply(string? Error = null, WearTarget? Target = null, WearTurn? Turn = null,
    bool Pending = false, string? Text = null, string? Spoken = null, byte[]? Jpeg = null);

internal sealed class WearLink(Context context)
{
    internal const string Path = "/personabot/wear/v1";
    internal const int MaximumBytes = 64 * 1024;
    private const string PhoneCapability = "personabot_phone";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 10 };

    internal static bool IsWatch(Context context) =>
        (context.Resources?.Configuration?.UiMode & UiMode.TypeMask) == UiMode.TypeWatch;

    internal static byte[] Encode<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("The watch message is too large.");
        return bytes;
    }

    internal static T Decode<T>(byte[] bytes) where T : class =>
        bytes.Length is > 0 and <= MaximumBytes && JsonSerializer.Deserialize<T>(bytes, Json) is { } value
            ? value : throw new InvalidDataException("Invalid watch message.");

    internal async Task<string> FindPhoneAsync(CancellationToken token)
    {
        using var client = WearableClass.GetCapabilityClient(context);
        using var info = await client.GetCapabilityAsync(PhoneCapability, CapabilityClient.FilterReachable).WaitAsync(token);
        var phones = info.Nodes.OrderByDescending(node => node.IsNearby).ToArray();
        if (phones.Length == 1) return phones[0].Id;
        if (phones.Count(node => node.IsNearby) == 1) return phones.First(node => node.IsNearby).Id;
        throw new InvalidOperationException(phones.Length == 0
            ? "Connect your watch to an Android phone with PersonaBot installed."
            : "Keep only the phone you want to use connected to the watch.");
    }

    internal async Task<WearReply> RequestAsync(string phone, WearRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var client = WearableClass.GetMessageClient(context);
        using var result = await client.SendRequest(phone, Path, Encode(request))
            .AsAsync<Java.Lang.Object>().WaitAsync(deadline.Token);
        if (result == null || JNIEnv.GetArray<byte>(result.Handle) is not { } bytes)
            throw new InvalidDataException("The phone did not respond.");
        var reply = Decode<WearReply>(bytes);
        if (reply.Error is { } error) throw new InvalidOperationException(error);
        return reply;
    }
}
