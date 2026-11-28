using Android.Content;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private const int ChatAttachmentPicker = 2;
    private readonly Dictionary<CompanionChatKey, CompanionUpload> _attachments = [];
    private CompanionChatKey? _attachmentTarget;

    private void PickChatAttachment(CompanionChatKey key)
    {
        using var picker = new Intent(Intent.ActionOpenDocument);
        picker.AddCategory(Intent.CategoryOpenable);
        picker.SetType("*/*");
        _attachmentTarget = key;
        try { StartActivityForResult(picker, ChatAttachmentPicker); }
        catch (ActivityNotFoundException)
        {
            _attachmentTarget = null;
            Toast.MakeText(this, Loc.Text("No file picker is available."), ToastLength.Long)?.Show();
        }
    }

    private async Task StageChatAttachmentAsync(CompanionChatKey key, global::Android.Net.Uri uri)
    {
        var client = _client;
        try
        {
            var upload = await Task.Run(async () =>
            {
                var resolver = ContentResolver ?? throw new IOException();
                const string displayName = "_display_name";
                using var info = resolver.Query(uri, [displayName], null, null, null);
                var name = info?.MoveToFirst() == true ? info.GetString(0) : null;
                name = string.IsNullOrWhiteSpace(name) ? "attachment" : name.Trim();
                if (name.Length > 160) throw new InvalidDataException(Loc.Text("The attachment name is too long."));
                using var source = resolver.OpenInputStream(uri) ?? throw new IOException();
                using var buffer = new MemoryStream();
                var chunk = new byte[64 * 1024];
                int count;
                while ((count = await source.ReadAsync(chunk)) != 0)
                {
                    if (buffer.Length + count > CompanionUpload.MaximumBytes)
                        throw new InvalidDataException(Loc.Text("Choose a file up to 3 MB."));
                    buffer.Write(chunk, 0, count);
                }
                if (buffer.Length == 0) throw new InvalidDataException(Loc.Text("The selected file is empty."));
                return new CompanionUpload(name, buffer.ToArray());
            });
            if (!ReferenceEquals(client, _client)) return;
            _attachments[key] = upload;
            if (_selected?.Key == key && _tab == Tab.Chats && _page != null) Show(Tab.Chats);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or Java.IO.IOException or Java.Lang.SecurityException or Java.Lang.IllegalArgumentException)
        {
            Toast.MakeText(this, ex is InvalidDataException ? ex.Message : Loc.Text("Could not read the selected file."), ToastLength.Long)?.Show();
        }
    }
}
