using System.Collections.Concurrent;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services.FileTransfer;

/// <summary>
/// Sends files and whole projects to another device on the Automaton network, and
/// receives them.
///
/// One instance per device plays both parts, because either end may start a transfer.
/// The shape is: manifest first, the receiver answers with what it already has, then only
/// the remainder is sent as chunks. A repeat send of a large project therefore costs a
/// manifest and nothing else.
///
/// Files land at the same absolute path they occupy on the sender. That is what makes
/// "send this project to that machine" mean what people expect when their machines are
/// laid out alike, and it is why every entry is checked to resolve inside the offered
/// root before a byte is written: a manifest from another machine must not be able to
/// reach into the rest of this one.
/// </summary>
public sealed class FileTransferService
{
    /// <summary>
    /// Bytes per chunk. Large enough that a big file is not thousands of frames, small
    /// enough that progress moves and one chunk is not a memory problem.
    /// </summary>
    private const int ChunkBytes = 256 * 1024;

    /// <summary>
    /// Files read and framed at once. The socket serializes the frames, so this buys the
    /// overlap of reading the next file while the last one is still going out rather than
    /// true parallel bandwidth - that would need a second connection between the devices,
    /// which the master-and-slaves topology does not have.
    /// </summary>
    private const int ConcurrentFiles = 4;

    /// <summary>
    /// How long to wait for the other end to answer the offer.
    ///
    /// Short, because the common reason for silence is that the other machine is running
    /// a build without this feature: its master has nothing listening for file messages
    /// and drops them, so no answer is ever coming. Five minutes of that looks like a
    /// hang; three quarters of a minute looks like the answer it is.
    /// </summary>
    private static readonly TimeSpan OfferTimeout = TimeSpan.FromSeconds(45);

    /// <summary>How long to wait for the receiver to report what it wrote.</summary>
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Suffix for a file still arriving, so a half-written file is never mistaken for a whole one.</summary>
    private const string PartSuffix = ".automaton-part";

    private readonly IFileTransferTransport _transport;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<FileTransferDecisionBody>> _pendingDecisions = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<FileTransferResultBody>> _pendingResults = new();
    private readonly ConcurrentDictionary<string, IncomingTransfer> _incoming = new();

    public FileTransferService(IFileTransferTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _transport.FileTransferMessageReceived += OnMessageReceived;
    }

    /// <summary>
    /// Asked before anything is written, with the manifest the sender offered. The host
    /// decides - a dialog, a timeout, a trusted-devices rule - and nothing lands until it
    /// returns true. Unset means refuse: a device with nobody to ask does not accept files.
    /// </summary>
    public Func<FileTransferOfferBody, string, Task<bool>>? AcceptOffer { get; set; }

    /// <summary>Progress while sending.</summary>
    public event Action<FileTransferProgress>? SendProgress;

    /// <summary>Progress while receiving.</summary>
    public event Action<FileTransferProgress>? ReceiveProgress;

    /// <summary>A transfer finished on this device, either end of it.</summary>
    public event Action<FileTransferResultBody>? TransferCompleted;

    /// <summary>
    /// Every file under <paramref name="directory"/>, as a manifest rooted there. Hidden
    /// and tooling directories are left out: sending a project means sending the work, not
    /// a gigabyte of build output and git objects.
    /// </summary>
    public static FileTransferOfferBody BuildOfferForDirectory(string directory, string label, string sourceDeviceName)
    {
        var root = Path.GetFullPath(directory);
        var offer = new FileTransferOfferBody
        {
            TransferId = Guid.NewGuid().ToString("N"),
            Root = root,
            Label = label,
            SourceDeviceName = sourceDeviceName
        };

        if (!Directory.Exists(root))
        {
            return offer;
        }

        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (IsExcluded(root, path))
            {
                continue;
            }

            var info = new FileInfo(path);
            offer.Files.Add(new FileTransferEntry
            {
                Path = ToRelative(root, path),
                Size = info.Length,
                ModifiedUtc = info.LastWriteTimeUtc
            });
        }

        return offer;
    }

    /// <summary>A manifest for a hand-picked set of files, rooted at their common directory.</summary>
    public static FileTransferOfferBody BuildOfferForFiles(IEnumerable<string> files, string sourceDeviceName)
    {
        var full = files.Select(Path.GetFullPath).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var root = CommonDirectory(full);

        var offer = new FileTransferOfferBody
        {
            TransferId = Guid.NewGuid().ToString("N"),
            Root = root,
            Label = full.Count == 1 ? Path.GetFileName(full[0]) : $"{full.Count} files",
            SourceDeviceName = sourceDeviceName
        };

        foreach (var path in full)
        {
            var info = new FileInfo(path);
            offer.Files.Add(new FileTransferEntry
            {
                Path = ToRelative(root, path),
                Size = info.Length,
                ModifiedUtc = info.LastWriteTimeUtc
            });
        }

        return offer;
    }

    /// <summary>
    /// Offers the manifest to a device and, if it is accepted, sends what that device
    /// asked for. Returns what the far end actually wrote.
    /// </summary>
    public async Task<FileTransferResultBody> SendAsync(
        FileTransferOfferBody offer,
        string targetDeviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);

        AutomatonDebug.Log($"FileTransferService.SendAsync: Entry - transferId={offer.TransferId}, files={offer.Files.Count}, bytes={offer.TotalBytes}, target={targetDeviceId}");

        if (!_transport.IsConnected)
        {
            return Failed(offer.TransferId, "There is no connection to that device.");
        }

        if (offer.Files.Count == 0)
        {
            return Failed(offer.TransferId, "Nothing to send.");
        }

        var decisionWaiter = new TaskCompletionSource<FileTransferDecisionBody>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resultWaiter = new TaskCompletionSource<FileTransferResultBody>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDecisions[offer.TransferId] = decisionWaiter;
        _pendingResults[offer.TransferId] = resultWaiter;

        try
        {
            await _transport.SendAsync(FileTransferMessageTypes.Offer, offer, targetDeviceId, cancellationToken).ConfigureAwait(false);

            var decision = await WaitFor(decisionWaiter.Task, OfferTimeout, cancellationToken).ConfigureAwait(false);
            if (decision is null)
            {
                return Failed(
                    offer.TransferId,
                    $"{targetDeviceId} did not answer within {OfferTimeout.TotalSeconds:0} seconds. It is connected, so the likeliest reason is that it is running a build without file transfer.");
            }

            if (!decision.Accepted)
            {
                AutomatonDebug.Log($"FileTransferService.SendAsync: refused - transferId={offer.TransferId}, reason={decision.Reason}");
                return Failed(offer.TransferId, decision.Reason ?? "The other device refused the transfer.");
            }

            var skip = new HashSet<string>(decision.Skip, StringComparer.OrdinalIgnoreCase);
            var toSend = offer.Files
                .Select((file, index) => (File: file, Index: index))
                .Where(item => !skip.Contains(item.File.Path))
                .ToList();

            AutomatonDebug.Log($"FileTransferService.SendAsync: accepted - sending {toSend.Count} of {offer.Files.Count} file(s), {toSend.Sum(i => i.File.Size)} byte(s)");

            await SendFilesAsync(offer, toSend, targetDeviceId, cancellationToken).ConfigureAwait(false);

            await _transport.SendAsync(
                FileTransferMessageTypes.Finished,
                new FileTransferFinishedBody { TransferId = offer.TransferId },
                targetDeviceId,
                cancellationToken).ConfigureAwait(false);

            var result = await WaitFor(resultWaiter.Task, ReplyTimeout, cancellationToken).ConfigureAwait(false)
                         ?? Failed(offer.TransferId, "The other device did not report a result.");

            AutomatonDebug.Log($"FileTransferService.SendAsync: Exit - transferId={offer.TransferId}, written={result.FilesWritten}, skipped={result.FilesSkipped}, error={result.Error ?? "(none)"}");
            TransferCompleted?.Invoke(result);
            return result;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FileTransferService.SendAsync: failed - transferId={offer.TransferId}: {ex.Message}");

            // Tell the far end, so a half-sent transfer does not sit there waiting.
            try
            {
                await _transport.SendAsync(
                    FileTransferMessageTypes.Finished,
                    new FileTransferFinishedBody { TransferId = offer.TransferId, Error = ex.Message },
                    targetDeviceId,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception notifyFailure)
            {
                AutomatonDebug.LogWarning($"FileTransferService.SendAsync: could not tell the other end the transfer failed: {notifyFailure.Message}");
            }

            return Failed(offer.TransferId, ex.Message);
        }
        finally
        {
            _pendingDecisions.TryRemove(offer.TransferId, out _);
            _pendingResults.TryRemove(offer.TransferId, out _);
        }
    }

    private async Task SendFilesAsync(
        FileTransferOfferBody offer,
        List<(FileTransferEntry File, int Index)> toSend,
        string targetDeviceId,
        CancellationToken cancellationToken)
    {
        var bytesTotal = toSend.Sum(item => item.File.Size);
        var bytesDone = 0L;
        var filesDone = 0;

        using var gate = new SemaphoreSlim(ConcurrentFiles);

        var sends = toSend.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var absolute = Path.Combine(offer.Root, item.File.Path.Replace('/', Path.DirectorySeparatorChar));
                await using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ChunkBytes, useAsync: true);

                var buffer = new byte[ChunkBytes];
                var offset = 0L;

                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, ChunkBytes), cancellationToken).ConfigureAwait(false);
                    var last = read == 0 || offset + read >= item.File.Size;

                    var payload = read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray();

                    await _transport.SendBinaryAsync(
                        FileTransferMessageTypes.Chunk,
                        new FileTransferChunkBody { TransferId = offer.TransferId, Index = item.Index, Offset = offset, Last = last },
                        payload,
                        targetDeviceId,
                        cancellationToken).ConfigureAwait(false);

                    offset += read;
                    Interlocked.Add(ref bytesDone, read);

                    if (last)
                    {
                        break;
                    }
                }

                var done = Interlocked.Increment(ref filesDone);
                SendProgress?.Invoke(new FileTransferProgress
                {
                    TransferId = offer.TransferId,
                    Label = offer.Label,
                    FilesDone = done,
                    FilesTotal = toSend.Count,
                    BytesDone = Interlocked.Read(ref bytesDone),
                    BytesTotal = bytesTotal,
                    CurrentPath = item.File.Path
                });
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(sends).ConfigureAwait(false);
    }

    private void OnMessageReceived(ConnectionEnvelope envelope, byte[]? payload)
    {
        if (envelope is null)
        {
            return;
        }

        try
        {
            switch (envelope.Type)
            {
                case FileTransferMessageTypes.Offer:
                    _ = HandleOfferAsync(Body<FileTransferOfferBody>(envelope), envelope.SourceDeviceId);
                    break;

                case FileTransferMessageTypes.Decision:
                    var decision = Body<FileTransferDecisionBody>(envelope);
                    if (decision is not null && _pendingDecisions.TryGetValue(decision.TransferId, out var decisionWaiter))
                    {
                        decisionWaiter.TrySetResult(decision);
                    }

                    break;

                case FileTransferMessageTypes.Chunk:
                    HandleChunk(Body<FileTransferChunkBody>(envelope), payload);
                    break;

                case FileTransferMessageTypes.Finished:
                    _ = HandleFinishedAsync(Body<FileTransferFinishedBody>(envelope), envelope.SourceDeviceId);
                    break;

                case FileTransferMessageTypes.Result:
                    var result = Body<FileTransferResultBody>(envelope);
                    if (result is not null && _pendingResults.TryGetValue(result.TransferId, out var resultWaiter))
                    {
                        resultWaiter.TrySetResult(result);
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FileTransferService.OnMessageReceived: {envelope.Type} failed - {ex.Message}");
        }
    }

    private async Task HandleOfferAsync(FileTransferOfferBody? offer, string sourceDeviceId)
    {
        if (offer is null)
        {
            return;
        }

        AutomatonDebug.Log($"FileTransferService.HandleOfferAsync: Entry - transferId={offer.TransferId}, from={offer.SourceDeviceName}, files={offer.Files.Count}, root={offer.Root}");

        async Task RefuseAsync(string reason)
        {
            AutomatonDebug.LogWarning($"FileTransferService.HandleOfferAsync: refusing {offer.TransferId} - {reason}");
            await _transport.SendAsync(
                FileTransferMessageTypes.Decision,
                new FileTransferDecisionBody { TransferId = offer.TransferId, Accepted = false, Reason = reason },
                sourceDeviceId).ConfigureAwait(false);
        }

        var unsafePath = offer.Files.FirstOrDefault(file => !ResolvesInsideRoot(offer.Root, file.Path));
        if (unsafePath is not null)
        {
            await RefuseAsync($"The manifest contains a path outside the folder it declared: {unsafePath.Path}").ConfigureAwait(false);
            return;
        }

        if (AcceptOffer is null)
        {
            await RefuseAsync("That device is not set up to receive files.").ConfigureAwait(false);
            return;
        }

        bool accepted;
        try
        {
            accepted = await AcceptOffer(offer, sourceDeviceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RefuseAsync($"The receiving device could not ask: {ex.Message}").ConfigureAwait(false);
            return;
        }

        if (!accepted)
        {
            await RefuseAsync("Declined on the receiving device.").ConfigureAwait(false);
            return;
        }

        // Skip existing is decided here rather than on arrival, so the bytes never move.
        var skip = new List<string>();
        foreach (var file in offer.Files)
        {
            if (File.Exists(Absolute(offer.Root, file.Path)))
            {
                skip.Add(file.Path);
            }
        }

        _incoming[offer.TransferId] = new IncomingTransfer(offer, sourceDeviceId, skip.Count);

        AutomatonDebug.Log($"FileTransferService.HandleOfferAsync: accepted {offer.TransferId}, skipping {skip.Count} file(s) already here");

        await _transport.SendAsync(
            FileTransferMessageTypes.Decision,
            new FileTransferDecisionBody { TransferId = offer.TransferId, Accepted = true, Skip = skip },
            sourceDeviceId).ConfigureAwait(false);
    }

    private void HandleChunk(FileTransferChunkBody? chunk, byte[]? payload)
    {
        if (chunk is null || payload is null || !_incoming.TryGetValue(chunk.TransferId, out var transfer))
        {
            return;
        }

        if (chunk.Index < 0 || chunk.Index >= transfer.Offer.Files.Count)
        {
            AutomatonDebug.LogWarning($"FileTransferService.HandleChunk: chunk for unknown file index {chunk.Index} on {chunk.TransferId}");
            return;
        }

        var entry = transfer.Offer.Files[chunk.Index];
        var destination = Absolute(transfer.Offer.Root, entry.Path);
        var part = destination + PartSuffix;

        lock (transfer.Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            using (var stream = new FileStream(part, chunk.Offset == 0 ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                stream.Seek(chunk.Offset, SeekOrigin.Begin);
                stream.Write(payload, 0, payload.Length);
            }

            transfer.BytesWritten += payload.Length;

            if (!chunk.Last)
            {
                return;
            }

            // Whole: take the part file's place, and carry the sender's timestamp so a
            // later "skip existing" comparison means something.
            File.Move(part, destination, overwrite: true);
            File.SetLastWriteTimeUtc(destination, entry.ModifiedUtc);
            transfer.FilesWritten++;
        }

        ReceiveProgress?.Invoke(new FileTransferProgress
        {
            TransferId = transfer.Offer.TransferId,
            Label = transfer.Offer.Label,
            FilesDone = transfer.FilesWritten,
            FilesTotal = transfer.Offer.Files.Count - transfer.FilesSkipped,
            BytesDone = transfer.BytesWritten,
            BytesTotal = transfer.Offer.TotalBytes,
            CurrentPath = entry.Path
        });
    }

    private async Task HandleFinishedAsync(FileTransferFinishedBody? finished, string sourceDeviceId)
    {
        if (finished is null || !_incoming.TryRemove(finished.TransferId, out var transfer))
        {
            return;
        }

        var result = new FileTransferResultBody
        {
            TransferId = finished.TransferId,
            FilesWritten = transfer.FilesWritten,
            FilesSkipped = transfer.FilesSkipped,
            BytesWritten = transfer.BytesWritten,
            Error = finished.Error
        };

        if (!string.IsNullOrEmpty(finished.Error))
        {
            AutomatonDebug.LogWarning($"FileTransferService.HandleFinishedAsync: sender reported failure on {finished.TransferId} - {finished.Error}");
            CleanUpParts(transfer);
        }

        AutomatonDebug.Log($"FileTransferService.HandleFinishedAsync: Exit - transferId={finished.TransferId}, written={result.FilesWritten}, skipped={result.FilesSkipped}, bytes={result.BytesWritten}");

        TransferCompleted?.Invoke(result);

        await _transport.SendAsync(FileTransferMessageTypes.Result, result, sourceDeviceId).ConfigureAwait(false);
    }

    private static void CleanUpParts(IncomingTransfer transfer)
    {
        foreach (var file in transfer.Offer.Files)
        {
            var part = Absolute(transfer.Offer.Root, file.Path) + PartSuffix;
            try
            {
                if (File.Exists(part))
                {
                    File.Delete(part);
                }
            }
            catch (IOException ex)
            {
                AutomatonDebug.LogWarning($"FileTransferService: could not remove {part} - {ex.Message}");
            }
        }
    }

    private static async Task<T?> WaitFor<T>(Task<T> task, TimeSpan timeout, CancellationToken cancellationToken) where T : class
    {
        var finished = await Task.WhenAny(task, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        return ReferenceEquals(finished, task) ? await task.ConfigureAwait(false) : null;
    }

    private static FileTransferResultBody Failed(string transferId, string error) =>
        new() { TransferId = transferId, Error = error };

    private static T? Body<T>(ConnectionEnvelope envelope) where T : class =>
        envelope.Body.ValueKind == JsonValueKind.Undefined || envelope.Body.ValueKind == JsonValueKind.Null
            ? null
            : JsonSerializer.Deserialize<T>(envelope.Body.GetRawText());

    private static string Absolute(string root, string relative) =>
        Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Whether a manifest entry stays inside the root it was offered under. The check that
    /// stops "..\..\Windows\System32\drivers\etc\hosts" from being a legal entry.
    /// </summary>
    public static bool ResolvesInsideRoot(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
        {
            return false;
        }

        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        string candidate;

        try
        {
            candidate = Absolute(fullRoot, relative);
        }
        catch (Exception)
        {
            return false;
        }

        return candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string ToRelative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string CommonDirectory(List<string> files)
    {
        if (files.Count == 0)
        {
            return string.Empty;
        }

        var common = Path.GetDirectoryName(files[0]) ?? string.Empty;

        foreach (var file in files.Skip(1))
        {
            var directory = Path.GetDirectoryName(file) ?? string.Empty;
            while (!string.IsNullOrEmpty(common) &&
                   !directory.StartsWith(common + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(directory, common, StringComparison.OrdinalIgnoreCase))
            {
                common = Path.GetDirectoryName(common) ?? string.Empty;
            }
        }

        return common;
    }

    /// <summary>
    /// Build output, version control internals and caches. Sending a project means sending
    /// the work: without this a modest repository is mostly .git objects and bin folders.
    /// </summary>
    private static bool IsExcluded(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return segments.Any(segment =>
            segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals(".vs", StringComparison.OrdinalIgnoreCase)) ||
            path.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class IncomingTransfer(FileTransferOfferBody offer, string sourceDeviceId, int filesSkipped)
    {
        public FileTransferOfferBody Offer { get; } = offer;

        public string SourceDeviceId { get; } = sourceDeviceId;

        public int FilesSkipped { get; } = filesSkipped;

        public object Gate { get; } = new();

        public int FilesWritten;

        public long BytesWritten;
    }
}
