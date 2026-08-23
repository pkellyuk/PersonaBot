using System.Text;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Lands attachments on the device that is actually going to run the turn.
///
/// Runs after the payload has crossed the protocol: staged bytes are written to disk
/// here, not on the sending device, because the path the model is told about has to
/// exist on the machine whose file tools will open it.
/// </summary>
public static class AttachmentMaterializer
{
    /// <summary>Folder, relative to the conversation working directory, that staged files land in.</summary>
    public const string StagingFolder = ".automaton/attachments";

    /// <summary>
    /// Writes staged attachments to disk under <paramref name="workingDirectory"/> and
    /// returns the user text with a description of every non-image attachment appended.
    ///
    /// Mutates the attachments in place: staged ones gain a <see cref="ChatAttachment.StagedPath"/>
    /// and drop their base64 payload, and text ones drop their decoded content. Both
    /// are now represented in the returned text, and leaving the payload on the message
    /// would double the size of every conversation state file that persists it.
    /// </summary>
    public static string Materialize(
        IReadOnlyList<ChatAttachment>? attachments,
        string userMessage,
        string workingDirectory)
    {
        if (attachments == null || attachments.Count == 0)
        {
            return userMessage;
        }

        AutomatonDebug.LogInfo(
            $"AttachmentMaterializer.Materialize: Entry - {attachments.Count} attachment(s), workingDirectory='{workingDirectory}'");

        var builder = new StringBuilder(userMessage ?? string.Empty);

        foreach (var attachment in attachments)
        {
            if (attachment.IsImage && string.IsNullOrEmpty(attachment.Error))
            {
                // Images go to the provider as real image content parts, so they need
                // no textual stand-in. Naming them is still worth it: without this the
                // model cannot tell which attachment a follow-up question refers to.
                Append(builder, $"[Attached image: {attachment.FileName}]");
                continue;
            }

            if (!string.IsNullOrEmpty(attachment.Error))
            {
                Append(builder, $"[Attachment '{attachment.FileName}' could not be attached: {attachment.Error}]");
                continue;
            }

            if (string.Equals(attachment.Kind, ChatAttachmentKind.Text, StringComparison.Ordinal))
            {
                Append(builder, FormatTextAttachment(attachment));
                attachment.TextContent = null;
                continue;
            }

            Append(builder, StageToDisk(attachment, workingDirectory));
        }

        var result = builder.ToString();
        AutomatonDebug.LogInfo(
            $"AttachmentMaterializer.Materialize: Exit - message grew from {userMessage?.Length ?? 0} to {result.Length} chars");
        return result;
    }

    private static string FormatTextAttachment(ChatAttachment attachment)
    {
        // A fence long enough that the file's own backticks cannot terminate it early.
        var fence = new string('`', LongestBacktickRun(attachment.TextContent) + 3);
        return $"<attachment name=\"{attachment.FileName}\" type=\"{attachment.MediaType}\">\n"
             + $"{fence}\n{attachment.TextContent}\n{fence}\n"
             + "</attachment>";
    }

    /// <summary>
    /// Writes the bytes somewhere the agent's Read/Shell tools can reach and hands the
    /// model the path. This is what makes "any file type" work without a decoder for
    /// each format - the agent already has tools that can open a PDF or a spreadsheet.
    /// </summary>
    private static string StageToDisk(ChatAttachment attachment, string workingDirectory)
    {
        if (string.IsNullOrEmpty(attachment.Base64Data))
        {
            return $"[Attachment '{attachment.FileName}' arrived with no content and was skipped.]";
        }

        try
        {
            var root = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.Combine(Path.GetTempPath(), "automaton")
                : workingDirectory;
            var folder = Path.Combine(root, StagingFolder.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(folder);

            // The id prefix keeps two attachments with the same name from colliding
            // across turns, which would silently swap one file's contents for another's.
            var safeName = MakeSafeFileName(attachment.FileName);
            var target = Path.Combine(folder, $"{attachment.Id[..8]}-{safeName}");

            File.WriteAllBytes(target, Convert.FromBase64String(attachment.Base64Data));
            attachment.StagedPath = target;
            attachment.Base64Data = null;

            AutomatonDebug.LogInfo($"AttachmentMaterializer: staged '{attachment.FileName}' to '{target}'");

            return $"<attachment name=\"{attachment.FileName}\" type=\"{attachment.MediaType}\" "
                 + $"size=\"{AttachmentPreparer.FormatSize(attachment.ByteSize)}\" path=\"{target}\">\n"
                 + "The user attached this file. Its contents are not inlined above - read the file at "
                 + "the path shown to see them, using whichever tool suits the format.\n"
                 + "</attachment>";
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AttachmentMaterializer.StageToDisk: {ex.GetType().Name}: {ex.Message}");
            attachment.Error = ex.Message;
            attachment.Base64Data = null;
            return $"[Attachment '{attachment.FileName}' could not be written to disk: {ex.Message}]";
        }
    }

    private static void Append(StringBuilder builder, string block)
    {
        if (builder.Length > 0)
        {
            builder.Append("\n\n");
        }
        builder.Append(block);
    }

    private static int LongestBacktickRun(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var longest = 0;
        var current = 0;
        foreach (var c in text)
        {
            if (c == '`')
            {
                current++;
                if (current > longest) longest = current;
            }
            else
            {
                current = 0;
            }
        }
        return longest;
    }

    private static string MakeSafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return "attachment";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        return builder.ToString();
    }
}
