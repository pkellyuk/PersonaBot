using System.Text.Json.Serialization;

namespace Automaton.Core.Services.FileTransfer;

/// <summary>
/// Message types for sending files between two devices on the Automaton network.
///
/// They ride the existing connection: a JSON envelope addressed with TargetDeviceId,
/// and for chunks a <see cref="ConnectionBinaryFrame"/> carrying the bytes after it —
/// the same framing the Director already uses for audio and screen frames.
/// </summary>
public static class FileTransferMessageTypes
{
    /// <summary>What the sender wants to send: the manifest, before any bytes move.</summary>
    public const string Offer = "file_transfer_offer";

    /// <summary>The receiver's answer, including which files it already has.</summary>
    public const string Decision = "file_transfer_decision";

    /// <summary>One slice of one file. Binary frame: this envelope, then the bytes.</summary>
    public const string Chunk = "file_transfer_chunk";

    /// <summary>The sender has no more to send.</summary>
    public const string Finished = "file_transfer_finished";

    /// <summary>What the receiver ended up writing, or why it stopped.</summary>
    public const string Result = "file_transfer_result";

    public static bool IsFileTransferMessage(string? type) => type is Offer or Decision or Chunk or Finished or Result;
}

/// <summary>One file in a transfer, addressed by the path it will occupy on the receiver.</summary>
public sealed class FileTransferEntry
{
    /// <summary>Path relative to <see cref="FileTransferOfferBody.Root"/>, using forward slashes.</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("modifiedUtc")]
    public DateTime ModifiedUtc { get; set; }
}

/// <summary>
/// The manifest. Sent first and answered before any bytes move, so the receiver can
/// show a human what is about to be written and drop what it already has.
/// </summary>
public sealed class FileTransferOfferBody
{
    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    /// <summary>
    /// The directory the paths hang off, mirrored: the same absolute path is used on the
    /// receiver. Every entry must resolve inside it, which is what stops a manifest from
    /// reaching out into the rest of the receiver's disk.
    /// </summary>
    [JsonPropertyName("root")]
    public string Root { get; set; } = string.Empty;

    /// <summary>What to call this in the prompt: a project name, or "3 files".</summary>
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("sourceDeviceName")]
    public string SourceDeviceName { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<FileTransferEntry> Files { get; set; } = new();

    [JsonIgnore]
    public long TotalBytes => Files.Sum(file => file.Size);
}

public sealed class FileTransferDecisionBody
{
    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; }

    /// <summary>Why not, when refused — shown to the sender rather than logged and lost.</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    /// <summary>
    /// Paths the receiver already has and does not want. Answered up front so the bytes
    /// are never sent at all: on a repeat send of a large project that is nearly all of it.
    /// </summary>
    [JsonPropertyName("skip")]
    public List<string> Skip { get; set; } = new();
}

/// <summary>The envelope of a binary frame; the bytes follow it.</summary>
public sealed class FileTransferChunkBody
{
    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    /// <summary>Index into the offer's file list, so the path is not repeated per chunk.</summary>
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("offset")]
    public long Offset { get; set; }

    /// <summary>Set on the last chunk of a file, so the receiver can close and move it.</summary>
    [JsonPropertyName("last")]
    public bool Last { get; set; }
}

public sealed class FileTransferFinishedBody
{
    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    /// <summary>Set when the sender gave up part way, so the receiver stops waiting.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class FileTransferResultBody
{
    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("filesWritten")]
    public int FilesWritten { get; set; }

    [JsonPropertyName("filesSkipped")]
    public int FilesSkipped { get; set; }

    [JsonPropertyName("bytesWritten")]
    public long BytesWritten { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonIgnore]
    public bool Succeeded => string.IsNullOrEmpty(Error);
}

/// <summary>Progress on a transfer, for whichever end is showing it.</summary>
public sealed class FileTransferProgress
{
    public string TransferId { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public int FilesDone { get; set; }

    public int FilesTotal { get; set; }

    public long BytesDone { get; set; }

    public long BytesTotal { get; set; }

    public string? CurrentPath { get; set; }

    public double Fraction => BytesTotal <= 0 ? 0 : Math.Clamp((double)BytesDone / BytesTotal, 0, 1);
}
