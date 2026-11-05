using System.Buffers.Binary;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using SkiaSharp;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class AttachmentInputTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "attachments-test", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task File_paths_with_spaces_are_bounded_prepared_and_not_staged_until_execution()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "notes with spaces.md"), "α😀\n``` code fence");
        await File.WriteAllBytesAsync(Path.Combine(_folder, "document.pdf"), [0, 1, 2, 3]);
        var prepared = await CliAttachments.PrepareAsync(["notes with spaces.md", "document.pdf"], _folder, default);
        Assert.Equal(ChatAttachmentKind.Text, prepared[0].Kind); Assert.Contains("α😀", prepared[0].TextContent);
        Assert.Equal(ChatAttachmentKind.Staged, prepared[1].Kind); Assert.NotNull(prepared[1].Base64Data);
        Assert.False(Directory.Exists(Path.Combine(_folder, ".automaton")));
        var content = AttachmentMaterializer.Materialize(prepared, "Read these", _folder);
        Assert.Contains("α😀", content); Assert.Contains("``````", content);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, await File.ReadAllBytesAsync(prepared[1].StagedPath!));
        Assert.Null(prepared[0].TextContent); Assert.Null(prepared[1].Base64Data);
    }

    [Fact]
    public async Task Missing_folders_oversize_files_and_cancellation_fail_before_materialization()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CliAttachments.PrepareAsync(["missing.txt"], _folder, default));
        await Assert.ThrowsAsync<ArgumentException>(() => CliAttachments.PrepareAsync([_folder], _folder, default));
        await File.WriteAllBytesAsync(Path.Combine(_folder, "empty.pdf"), []);
        await Assert.ThrowsAsync<ArgumentException>(() => CliAttachments.PrepareAsync(["empty.pdf"], _folder, default));
        var oversized = Path.Combine(_folder, "large.bin"); using (var file = File.Create(oversized)) file.SetLength(CliAttachments.MaxTotalBytes + 1);
        await Assert.ThrowsAsync<ArgumentException>(() => CliAttachments.PrepareAsync([oversized], _folder, default));
        await Assert.ThrowsAsync<ArgumentException>(() => CliAttachments.PrepareAsync(Enumerable.Repeat("file.txt", 9).ToArray(), _folder, default));
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CliAttachments.PrepareAsync(["missing.txt"], _folder, stop.Token));
        Assert.False(Directory.Exists(Path.Combine(_folder, ".automaton")));
    }

    [Fact]
    public async Task Image_dimensions_are_checked_before_decode_and_images_are_prepared_for_the_existing_transport()
    {
        var imagePath = Path.Combine(_folder, "image with spaces.png");
        using (var image = new SKBitmap(20, 10)) File.WriteAllBytes(imagePath, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        var imageAttachment = Assert.Single(await CliAttachments.PrepareAsync([imagePath], _folder, default));
        Assert.True(imageAttachment.IsImage); Assert.StartsWith("image/", imageAttachment.MediaType);
        Assert.NotEmpty(imageAttachment.Base64Data!);
        CliAttachments.ValidateProvider([imageAttachment], "openai-compatible");
        Assert.Throws<InvalidOperationException>(() => CliAttachments.ValidateProvider([imageAttachment], "mock"));
        Assert.Throws<InvalidOperationException>(() => CliAttachments.ValidateProvider([new() { Kind = ChatAttachmentKind.Image, Error = "Missing cached image" }], "llamacpp"));
        var bomb = await File.ReadAllBytesAsync(imagePath);
        BinaryPrimitives.WriteInt32BigEndian(bomb.AsSpan(16, 4), 10000); BinaryPrimitives.WriteInt32BigEndian(bomb.AsSpan(20, 4), 10000);
        uint crc = 0xffffffff;
        foreach (var value in bomb.AsSpan(12, 17)) { crc ^= value; for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u); }
        BinaryPrimitives.WriteUInt32BigEndian(bomb.AsSpan(29, 4), ~crc);
        var bombPath = Path.Combine(_folder, "huge.png"); await File.WriteAllBytesAsync(bombPath, bomb);
        Assert.Contains("decoded-frame budget", (await Assert.ThrowsAsync<ArgumentException>(() => CliAttachments.PrepareAsync([bombPath], _folder, default))).Message);
    }

    [Fact]
    public async Task Image_payloads_are_cached_once_and_absent_from_canonical_JSON_and_recovery_snapshots()
    {
        var imagePath = Path.Combine(_folder, "image.png"); using (var image = new SKBitmap(10, 10)) File.WriteAllBytes(imagePath, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        var attachment = Assert.Single(await CliAttachments.PrepareAsync([imagePath], _folder, default));
        var payload = attachment.Base64Data;
        var id = "image-state-" + Guid.NewGuid().ToString("N"); var persistence = new CliConversationPersistence(id); await persistence.LoadStateAsync();
        var state = new ConversationState { Directory = _folder, Worktree = _folder, Messages = [new() { Id = "message", Role = "user", Content = "Image", Attachments = [attachment] }] };
        persistence.Checkpoint(state);
        var checkpoint = ConfigDatabase.Instance.ExecuteScalar<string>("SELECT Snapshot FROM CliConversationRecovery WHERE StateId=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", id))!;
        Assert.DoesNotContain(payload!, checkpoint); Assert.Equal(payload, attachment.Base64Data);
        var recovered = Assert.IsType<ConversationState>(await new CliConversationPersistence(id).LoadStateAsync());
        Assert.Equal(payload, recovered.Messages[0].Attachments[0].Base64Data);
        var saved = ConfigDatabase.Instance.ExecuteScalar<string>("SELECT State FROM ConversationState WHERE Id=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", id))!;
        Assert.DoesNotContain(payload!, saved);
        Assert.Equal(payload, Convert.ToBase64String(AttachmentStore.TryLoad(attachment.Id)!));
        var again = Assert.IsType<ConversationState>(await new CliConversationPersistence(id).LoadStateAsync());
        Assert.Equal(payload, again.Messages[0].Attachments[0].Base64Data);
        attachment.Base64Data = Convert.ToBase64String([1, 2, 3]);
        Assert.Throws<IOException>(() => CliAttachmentPersistence.Durable(state));
    }

    [Fact]
    public async Task Batch_text_and_staged_attachments_are_persisted_without_false_missing_payload_errors_on_resume()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "notes.md"), "Attached α😀 text");
        await File.WriteAllBytesAsync(Path.Combine(_folder, "report.pdf"), [1, 2, 3]);
        var id = "attach-batch-" + Guid.NewGuid().ToString("N");
        var provider = new RecordingProvider();
        var result = await Run(provider, id, ["--attach", "notes.md", "--attach", "report.pdf", "--allow-tool", "read"]);
        Assert.Equal(0, result.Result.ExitCode); Assert.Contains("Attached α😀 text", provider.Messages.Single(message => message.Role == "user").Content);
        Assert.Equal(2, provider.Messages.Single(message => message.Role == "user").Attachments.Count);
        var saved = Assert.IsType<ConversationState>(await new CliConversationPersistence(id).LoadStateAsync());
        Assert.All(saved.Messages.Single(message => message.Role == "user").Attachments, attachment => Assert.Null(attachment.Error));
        Assert.DoesNotContain("base64Data\":\"", result.Output);
        Assert.Contains("\"attachments\"", result.Output);
    }

    [Fact]
    public async Task Invalid_input_or_a_missing_read_capability_never_calls_the_provider_or_creates_a_chat()
    {
        await File.WriteAllBytesAsync(Path.Combine(_folder, "report.pdf"), [1, 2, 3]);
        using (var image = new SKBitmap(2, 2)) File.WriteAllBytes(Path.Combine(_folder, "image.png"), image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        foreach (var (path, exit) in new[] { ("missing.txt", 2), ("report.pdf", 5), ("image.png", 5) })
        {
            var id = "attach-refused-" + Guid.NewGuid().ToString("N"); var provider = new RecordingProvider();
            var result = await Run(provider, id, ["--attach", path]);
            Assert.Equal(exit, result.Result.ExitCode); Assert.Equal(0, provider.Calls);
            Assert.Null(await new CliConversationPersistence(id).LoadStateAsync());
        }
        Assert.False(Directory.Exists(Path.Combine(_folder, ".automaton")));
    }

    [Fact]
    public async Task A_failed_canonical_save_retains_a_metadata_checkpoint_and_recovery_restores_the_cached_image()
    {
        var imagePath = Path.Combine(_folder, "recover.png"); using (var image = new SKBitmap(2, 2)) File.WriteAllBytes(imagePath, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        var attachment = Assert.Single(await CliAttachments.PrepareAsync([imagePath], _folder, default));
        var id = "image-save-fail-" + Guid.NewGuid().ToString("N"); var persistence = new CliConversationPersistence(id); await persistence.LoadStateAsync();
        var state = new ConversationState { Directory = _folder, Worktree = _folder, Messages = [new() { Id = "user", Role = "user", Content = "Image", Attachments = [attachment] }] };
        var trigger = "reject_image_" + Guid.NewGuid().ToString("N");
        ConfigDatabase.Instance.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON ConversationState WHEN NEW.Id='{id}' BEGIN SELECT RAISE(FAIL, 'Injected save failure'); END");
        try { Assert.False(await persistence.SaveStateAsync(state)); }
        finally { ConfigDatabase.Instance.Execute($"DROP TRIGGER {trigger}"); }
        var snapshot = ConfigDatabase.Instance.ExecuteScalar<string>("SELECT Snapshot FROM CliConversationRecovery WHERE StateId=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", id))!;
        Assert.DoesNotContain(attachment.Base64Data!, snapshot);
        var recovered = Assert.IsType<ConversationState>(await new CliConversationPersistence(id).LoadStateAsync());
        Assert.Equal(attachment.Base64Data, recovered.Messages[0].Attachments[0].Base64Data);
        Assert.Single(recovered.Messages, message => message.Role == "user");
    }

    [Fact]
    public async Task Legacy_inline_image_checkpoints_match_an_already_committed_metadata_snapshot_without_false_conflicts()
    {
        var imagePath = Path.Combine(_folder, "old.png"); using (var image = new SKBitmap(2, 2)) File.WriteAllBytes(imagePath, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        var attachment = Assert.Single(await CliAttachments.PrepareAsync([imagePath], _folder, default));
        var id = "old-image-" + Guid.NewGuid().ToString("N"); var persistence = new CliConversationPersistence(id); await persistence.LoadStateAsync();
        var state = new ConversationState { Directory = _folder, Worktree = _folder, Messages = [new() { Id = "user", Role = "user", Content = "Image", Attachments = [attachment] }] };
        Assert.True(await persistence.SaveStateAsync(state)); var revision = state.Revision;
        ConfigDatabase.Instance.Execute("INSERT INTO CliConversationRecovery(StateId,BaseRevision,Snapshot,CapturedAt) VALUES(@id,0,@snapshot,@now)",
            new Microsoft.Data.Sqlite.SqliteParameter("@id", id), new("@snapshot", JsonSerializer.Serialize(state)), new("@now", DateTimeOffset.UtcNow.ToString("O")));
        var next = new CliConversationPersistence(id); var loaded = Assert.IsType<ConversationState>(await next.LoadStateAsync());
        Assert.Equal(revision, loaded.Revision); Assert.Null(next.RecoveryNotice); Assert.Single(loaded.Messages);
        Assert.Equal(attachment.Base64Data, loaded.Messages[0].Attachments[0].Base64Data);
    }

    [Fact]
    public void Repeated_attachment_options_support_an_attachment_only_turn_and_keep_strict_argument_validation()
    {
        var parsed = CliCommandLine.Parse(["run", "--attach", "one file.txt", "--attach", "two.png"]);
        Assert.Equal("", parsed.Prompt); Assert.Equal(new[] { "one file.txt", "two.png" }, parsed.Attachments);
        Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["run", "--attach"]));
        Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["run", .. Enumerable.Repeat(new[] { "--attach", "file" }, 9).SelectMany(item => item)]));
    }

    private async Task<(CliRunResult Result, string Output)> Run(RecordingProvider provider, string id, string[] args)
    {
        var options = CliCommandLine.Parse(["run", "Inspect files", "--cwd", _folder, "--format", "jsonl", .. args]);
        var config = new AppConfig { Llm = new() { Provider = "test", Model = "model" }, Providers = new() { ["test"] = new() { Type = "mock" } } };
        var persistence = new CliConversationPersistence(id); var saved = await persistence.LoadStateAsync();
        var stdout = new StringWriter(); using var output = new CliRunOutput("jsonl", stdout, new StringWriter());
        var result = await new CliBatchRunner(provider, new ToolRegistry(), config, "System").RunAsync(options, options.Prompt!, persistence, saved, output, default);
        output.Finish(result); return (result, stdout.ToString());
    }

    private sealed class RecordingProvider : IAIProvider
    {
        internal int Calls; internal List<Message> Messages = [];
        public string Id => "recording";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        { Calls++; Messages = messages.ToList(); return Task.FromResult(new AIResponse { Text = "Done" }); }
    }
}
