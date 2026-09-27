using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services.FileTransfer;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Sending a project to another machine, end to end: two services wired to each other
/// through a transport pair that behaves like the real one — JSON envelopes addressed by
/// device id, chunks as an envelope plus a payload.
///
/// Files land at the same absolute path they occupy on the sender, which is what makes
/// the manifest's paths worth checking before anything is written.
/// </summary>
public sealed class FileTransferTests : IDisposable
{
    private readonly string _sourceRoot;
    private readonly string _targetRoot;
    private readonly LoopbackTransport _senderTransport = new("sender-device", "RELAY");
    private readonly LoopbackTransport _receiverTransport = new("receiver-device", "DESKTOP-DEMO");
    private readonly FileTransferService _sender;
    private readonly FileTransferService _receiver;

    public FileTransferTests()
    {
        var directory = Path.Combine(Path.GetTempPath(), "automaton-transfer-tests", Guid.NewGuid().ToString("N"));
        _sourceRoot = Path.Combine(directory, "source");
        _targetRoot = Path.Combine(directory, "target");
        Directory.CreateDirectory(_sourceRoot);
        Directory.CreateDirectory(_targetRoot);

        LoopbackTransport.Pair(_senderTransport, _receiverTransport);
        _sender = new FileTransferService(_senderTransport);
        _receiver = new FileTransferService(_receiverTransport);
        _receiver.AcceptOffer = (_, _) => Task.FromResult(true);
        _receiverTransport.RewriteOfferRootTo = _targetRoot;
    }

    [Fact]
    public async Task AWholeProjectArrivesAtTheSamePathOnTheOtherMachine()
    {
        Write("src/main.lua", "print('hello')");
        Write("assets/map.json", new string('x', 700_000));   // several chunks
        Write("README.md", "# Houseyboots");

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.FilesWritten);
        Assert.Equal(0, result.FilesSkipped);

        Assert.Equal("print('hello')", File.ReadAllText(Path.Combine(_targetRoot, "src", "main.lua")));
        Assert.Equal("# Houseyboots", File.ReadAllText(Path.Combine(_targetRoot, "README.md")));
        Assert.Equal(700_000, new FileInfo(Path.Combine(_targetRoot, "assets", "map.json")).Length);
    }

    [Fact]
    public async Task FilesAlreadyOnTheOtherMachineAreNeverSent()
    {
        Write("keep.txt", "original on both");
        Write("new.txt", "only on the sender");

        Directory.CreateDirectory(_targetRoot);
        File.WriteAllText(Path.Combine(_targetRoot, "keep.txt"), "the receiver's own copy");

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(1, result.FilesWritten);
        Assert.Equal(1, result.FilesSkipped);

        // Skip existing means exactly that: the receiver's copy is untouched, and the
        // bytes for it never went over the wire at all.
        Assert.Equal("the receiver's own copy", File.ReadAllText(Path.Combine(_targetRoot, "keep.txt")));
        Assert.Equal("only on the sender", File.ReadAllText(Path.Combine(_targetRoot, "new.txt")));
        Assert.Single(_senderTransport.SentChunkIndexes.Distinct());
    }

    [Fact]
    public async Task NothingIsWrittenUntilTheReceivingDeviceAgrees()
    {
        Write("secret.txt", "should never arrive");
        _receiver.AcceptOffer = (_, _) => Task.FromResult(false);

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.False(result.Succeeded);
        Assert.Contains("Declined", result.Error);
        Assert.False(File.Exists(Path.Combine(_targetRoot, "secret.txt")));
        Assert.Empty(_senderTransport.SentChunkIndexes);
    }

    [Fact]
    public async Task ADeviceWithNobodyToAskRefuses()
    {
        Write("file.txt", "x");
        _receiver.AcceptOffer = null;

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.False(result.Succeeded);
        Assert.Contains("not set up to receive", result.Error);
    }

    [Fact]
    public async Task AManifestThatReachesOutsideItsRootIsRefusedWhole()
    {
        // Mirroring the sender's path is what makes this feature useful and is also what
        // makes it dangerous: the receiver is being handed absolute paths by another
        // machine. One bad entry refuses the transfer rather than being dropped quietly.
        Write("fine.txt", "x");

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");
        offer.Files.Add(new FileTransferEntry { Path = "../../Windows/System32/drivers/etc/hosts", Size = 1 });

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.False(result.Succeeded);
        Assert.Contains("outside the folder", result.Error);
        Assert.False(File.Exists(Path.Combine(_targetRoot, "fine.txt")));
    }

    [Theory]
    [InlineData("src/main.lua", true)]
    [InlineData("deep/nested/file.txt", true)]
    [InlineData("../escape.txt", false)]
    [InlineData("../../Windows/System32/config", false)]
    [InlineData("C:/Windows/System32/config", false)]
    [InlineData("", false)]
    public void OnlyPathsInsideTheOfferedRootAreLegal(string relative, bool expected)
    {
        Assert.Equal(expected, FileTransferService.ResolvesInsideRoot(_sourceRoot, relative));
    }

    [Fact]
    public async Task PickedFilesKeepTheirStructureRatherThanBeingFlattened()
    {
        // The manifest is rooted at the common directory of what was picked, so two files
        // from different folders of one project arrive in those same folders.
        Write("src/main.lua", "code");
        Write("assets/map.json", "data");
        Write("untouched.txt", "not picked");

        var picked = new[]
        {
            Path.Combine(_sourceRoot, "src", "main.lua"),
            Path.Combine(_sourceRoot, "assets", "map.json")
        };

        var offer = FileTransferService.BuildOfferForFiles(picked, "RELAY");

        Assert.Equal(_sourceRoot, offer.Root);
        Assert.Equal(new[] { "assets/map.json", "src/main.lua" }, offer.Files.Select(file => file.Path).OrderBy(path => path));
        Assert.Equal("2 files", offer.Label);

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("code", File.ReadAllText(Path.Combine(_targetRoot, "src", "main.lua")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(_targetRoot, "assets", "map.json")));
        Assert.False(File.Exists(Path.Combine(_targetRoot, "untouched.txt")));
    }

    [Fact]
    public void OneFileIsNamedAfterItself()
    {
        Write("notes.md", "x");

        var offer = FileTransferService.BuildOfferForFiles(new[] { Path.Combine(_sourceRoot, "notes.md") }, "RELAY");

        Assert.Equal("notes.md", offer.Label);
        Assert.Equal("notes.md", Assert.Single(offer.Files).Path);
    }

    [Fact]
    public void BuildOutputAndVersionControlAreLeftBehind()
    {
        Write("src/main.lua", "code");
        Write(".git/objects/ab/cdef", "git internals");
        Write("bin/Debug/app.dll", "build output");
        Write("node_modules/left-pad/index.js", "dependency");

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");

        Assert.Equal(new[] { "src/main.lua" }, offer.Files.Select(file => file.Path));
    }

    [Fact]
    public async Task APartlyArrivedFileIsNotLeftLookingComplete()
    {
        Write("big.bin", new string('y', 600_000));

        var offer = FileTransferService.BuildOfferForDirectory(_sourceRoot, "Houseyboots", "RELAY");

        // The connection drops after the first chunk.
        _senderTransport.FailBinaryAfter = 1;

        var result = await _sender.SendAsync(offer, "receiver-device");

        Assert.False(result.Succeeded);
        Assert.False(File.Exists(Path.Combine(_targetRoot, "big.bin")));
        Assert.Empty(Directory.Exists(_targetRoot)
            ? Directory.GetFiles(_targetRoot, "*.automaton-part", SearchOption.AllDirectories)
            : Array.Empty<string>());
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_sourceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_sourceRoot)!, recursive: true);
        }
        catch (IOException)
        {
            // A held handle is not worth failing a passing test over.
        }
    }

    /// <summary>
    /// Two of these hand envelopes straight to each other, the way the master relays
    /// between devices. Synchronous delivery keeps the tests deterministic.
    /// </summary>
    private sealed class LoopbackTransport(string deviceId, string deviceName) : IFileTransferTransport
    {
        private LoopbackTransport? _peer;

        public string LocalDeviceId { get; } = deviceId;

        public string LocalDeviceName { get; } = deviceName;

        public bool IsConnected => _peer is not null;

        /// <summary>Chunk frames this end actually put on the wire, for asserting what was not sent.</summary>
        public List<int> SentChunkIndexes { get; } = new();

        /// <summary>
        /// Stands in for the far machine having the same path: the offer arrives here
        /// rooted somewhere else, so one filesystem can play both devices.
        /// </summary>
        public string? RewriteOfferRootTo { get; set; }

        /// <summary>Drop the connection after this many chunks, to model a transfer failing part way.</summary>
        public int? FailBinaryAfter { get; set; }

        public event Action<ConnectionEnvelope, byte[]?>? FileTransferMessageReceived;

        public static void Pair(LoopbackTransport one, LoopbackTransport other)
        {
            one._peer = other;
            other._peer = one;
        }

        public Task SendAsync(string type, object body, string targetDeviceId, CancellationToken cancellationToken = default)
        {
            Deliver(type, body, null);
            return Task.CompletedTask;
        }

        public Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, CancellationToken cancellationToken = default)
        {
            if (FailBinaryAfter is { } limit && SentChunkIndexes.Count >= limit)
            {
                throw new IOException("the connection dropped");
            }

            SentChunkIndexes.Add((body as FileTransferChunkBody)?.Index ?? -1);
            Deliver(type, body, payload);
            return Task.CompletedTask;
        }

        private void Deliver(string type, object body, byte[]? payload)
        {
            var element = JsonSerializer.SerializeToElement(body);

            if (type == FileTransferMessageTypes.Offer && _peer?.RewriteOfferRootTo is { } root)
            {
                var offer = JsonSerializer.Deserialize<FileTransferOfferBody>(element.GetRawText())!;
                offer.Root = root;
                element = JsonSerializer.SerializeToElement(offer);
            }

            var envelope = new ConnectionEnvelope
            {
                Type = type,
                SourceDeviceId = LocalDeviceId,
                TargetDeviceId = _peer?.LocalDeviceId,
                Body = element
            };

            _peer?.FileTransferMessageReceived?.Invoke(envelope, payload);
        }
    }
}
