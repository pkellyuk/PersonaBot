using System.Diagnostics;
using System.Text;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace PersonaBot;

/// <summary>
/// Composer attachments, the PersonaBot way of Automaton's <see cref="AttachmentMaterializer"/>: it lands
/// attachments "on the device that runs the turn", and for PersonaBot that is the Linux testing computer,
/// not the user's PC. Images go to the AI as image parts and text files are inlined, exactly as Automaton
/// does (its materializer formats both). Every other file is copied into the guest at
/// <see cref="GuestFolder"/>, and the AI is told the path so its guest tools can open it. Nothing on the
/// host is exposed: only files the operator chose to attach reach the guest, and never a host path.
/// </summary>
public static class GuestAttachments
{
    /// <summary>Where attached files land in the guest: on its persistent disk, readable by the desktop user.</summary>
    public const string GuestFolder = "/opt/personabot/attachments";

    /// <summary>Largest file copied into the guest; the guest shell is a serial link, so big files take a while.</summary>
    public const long MaxGuestFileBytes = 16L * 1024 * 1024;

    // Bytes per shell call: base64 of this stays well under GuestShell's 128 KB script limit.
    private const int Base64ChunkBytes = 60 * 1024;
    private const int OctalChunkBytes = 18 * 1024;

    /// <summary>
    /// Turns the operator's text and attachments into what the AI receives: the text, extended with
    /// Automaton-format descriptions of every non-image attachment, and the image attachments to send as
    /// image parts. Files that are neither image nor text are copied into the guest first.
    /// </summary>
    public static async Task<(string Text, List<ChatAttachment> Images)> MaterializeAsync(
        IGuestShell shell, IReadOnlyList<ChatAttachment> attachments, string text, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(status);
        Trace.WriteLine($"GuestAttachments.MaterializeAsync enter: {attachments.Count} attachment(s)");
        // Images, text and failed attachments: Automaton's own formatting. Copies, so the composer's chips keep their data.
        var local = attachments.Where(a => a.IsImage || a.Kind == ChatAttachmentKind.Text || !string.IsNullOrEmpty(a.Error)).Select(Copy).ToList();
        var builder = new StringBuilder(AttachmentMaterializer.Materialize(local, text, workingDirectory: ""));
        foreach (var file in attachments.Where(a => !a.IsImage && a.Kind != ChatAttachmentKind.Text && string.IsNullOrEmpty(a.Error)))
        {
            builder.Append("\n\n").Append(await StageInGuestAsync(shell, file, status, token));
        }
        var images = local.Where(a => a.IsImage && string.IsNullOrEmpty(a.Error) && !string.IsNullOrEmpty(a.Base64Data)).ToList();
        Trace.WriteLine($"GuestAttachments.MaterializeAsync exit: {images.Count} image(s), text {text.Length} -> {builder.Length} chars");
        return (builder.ToString(), images);
    }

    /// <summary>Copies one file into the guest and returns the description the AI is given.</summary>
    private static async Task<string> StageInGuestAsync(IGuestShell shell, ChatAttachment file, Action<string> status, CancellationToken token)
    {
        if (string.IsNullOrEmpty(file.Base64Data))
        {
            return $"[Attachment '{file.FileName}' arrived with no content and was skipped.]";
        }
        var bytes = Convert.FromBase64String(file.Base64Data);
        if (bytes.LongLength > MaxGuestFileBytes)
        {
            return $"[Attachment '{file.FileName}' ({AttachmentPreparer.FormatSize(bytes.LongLength)}) is larger than the {AttachmentPreparer.FormatSize(MaxGuestFileBytes)} that can be copied into the testing computer, so it was not attached.]";
        }
        var target = $"{GuestFolder}/{file.Id[..8]}-{SafeName(file.FileName)}";
        Trace.WriteLine($"GuestAttachments.StageInGuestAsync enter: '{file.FileName}' ({bytes.Length} bytes) -> {target}");
        status($"Copying {file.FileName} ({AttachmentPreparer.FormatSize(bytes.LongLength)}) into the testing computer…");
        var quoted = GuestShellText.Quote(target);
        Require(await shell.ExecuteAsync($"mkdir -p {GuestShellText.Quote(GuestFolder)} && chmod 755 {GuestShellText.Quote(GuestFolder)} && : > {quoted}.part", token), file);
        var useBase64 = (await shell.ExecuteAsync("command -v base64 >/dev/null 2>&1 && echo HAS_BASE64", token)).Contains("HAS_BASE64", StringComparison.Ordinal);
        var chunkSize = useBase64 ? Base64ChunkBytes : OctalChunkBytes;
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            token.ThrowIfCancellationRequested();
            var chunk = bytes.AsSpan(offset, Math.Min(chunkSize, bytes.Length - offset)).ToArray();
            var script = useBase64
                ? $"printf '%s' '{Convert.ToBase64String(chunk)}' | base64 -d >> {quoted}.part"
                : $"printf '%b' '{GuestShellText.Octal(chunk)}' >> {quoted}.part";
            Require(await shell.ExecuteAsync(script, token), file);
        }
        // Check the size before publishing the file under its real name.
        var check = await shell.ExecuteAsync($"test \"$(wc -c < {quoted}.part | tr -d ' ')\" = {bytes.Length} && mv {quoted}.part {quoted} && chmod 644 {quoted}", token);
        Require(check, file);
        Trace.WriteLine($"GuestAttachments.StageInGuestAsync exit: copied with {(useBase64 ? "base64" : "octal")}");
        return $"<attachment name=\"{file.FileName}\" type=\"{file.MediaType}\" size=\"{AttachmentPreparer.FormatSize(file.ByteSize)}\" path=\"{target}\">\n"
             + "The operator attached this file. It has been copied into your Linux computer at the path shown; its contents are not inlined above. "
             + "Open or read it there, using whichever tool suits the format.\n"
             + "</attachment>";
    }

    private static void Require(string output, ChatAttachment file)
    {
        if (!output.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
        {
            throw new IOException($"Copying '{file.FileName}' into the testing computer failed.");
        }
    }

    /// <summary>A file name safe for the guest: letters, digits, dot, dash and underscore only.</summary>
    public static string SafeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var cleaned = new string(Path.GetFileName(name).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray()).Trim('.');
        return cleaned.Length == 0 ? "attachment" : cleaned[..Math.Min(cleaned.Length, 80)];
    }

    private static ChatAttachment Copy(ChatAttachment a) => new()
    {
        Id = a.Id, FileName = a.FileName, MediaType = a.MediaType, Kind = a.Kind, ByteSize = a.ByteSize,
        Base64Data = a.Base64Data, TextContent = a.TextContent, StagedPath = null, Error = a.Error
    };
}
