using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using InputLoop = Automaton.Cli.Testing.NativeInputLoopHarness;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Tui = Terminal.Gui.Application;
using Host = Automaton.Cli.Services.Application;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static int _cycles, _batches, _scripts, _cancelledScripts, _reconnects, _cancelledSends;
    private static int _inputLoopChecks, _inputKeys, _attachmentChecks;
    private static long _maxTreeBytes, _maxCycleMilliseconds;
    private static readonly List<Sample> Samples = [];
    private static Probes.Child[] _uiHelpers = [];
    private static readonly Stopwatch Elapsed = new();
    private static string _results = "";
    private static long _databaseSynchronous;
    private sealed record Sample(double Seconds, long ManagedBytes, long PrivateBytes, long WorkingSet, int Handles, int Threads, int DirectChildren, int UnexpectedChildren, int TreePeers, long TreeBytes, int QueueFrames, long QueueBytes);
    private static int Main(string[] args)
    {
        FakeDriver.FakeBehaviors = new FakeDriver.Behaviors();
        typeof(FakeDriver.Behaviors).GetProperty(nameof(FakeDriver.Behaviors.UseFakeClipboard))!
            .SetValue(FakeDriver.FakeBehaviors, true);
        _results = Path.GetFullPath(args[0]); var root = Path.GetFullPath(args[1]); var seconds = int.Parse(args[2]);
        if (seconds is < 5 or > 86400) throw new ArgumentException("Soak duration must be 5–86400 seconds.");
        var profile = Path.Combine(root, "profile"); var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        Environment.SetEnvironmentVariable(CliProfileSession.HomeEnvironmentVariable, profile);
        Environment.SetEnvironmentVariable(ConnectionConfigService.ConnectionModeOverrideVariable, "None");
        AutomatonPaths.ConfigureHomeDirectory(profile); CliDatabaseBootstrap.Configure();
        CliProfileSession? lease = CliProfileSession.Open(); AppShell? shell = null; Loopback? link = null;
        var queue = new CliSocketSendQueue(new() { Frames = 64, Bytes = 2 * 1024 * 1024, GlobalBytes = 4 * 1024 * 1024, SendTimeout = TimeSpan.FromSeconds(3), CancellationGrace = TimeSpan.FromMilliseconds(150) });
        var pageWork = new CliHostedWork(CancellationToken.None); using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); }; Console.CancelKeyPress += cancel;
        try
        {
            _databaseSynchronous = ConfigDatabase.Instance.ExecuteScalar<long>("PRAGMA synchronous");
            if (_databaseSynchronous != 2) throw new InvalidOperationException("The CLI soak must exercise FULL database synchronization.");
            var state = new ConversationState { SessionId = "soak-large", Directory = workspace, Worktree = workspace, Agent = "cli", DisplayName = "10,000 saved messages",
                Messages = Enumerable.Range(0, 10000).Select(i => new Message { Id = "large-" + i, Role = i % 2 == 0 ? "user" : "assistant", Content = $"Message {i}: Unicode α 界 e\u0301 and `code`." }).ToList() };
            var persistence = new CliConversationPersistence("soak-large"); Require(persistence.SaveStateAsync(state).GetAwaiter().GetResult(), "Large transcript save failed.");
            Require(new CliConversationPersistence("soak-large").LoadStateAsync().GetAwaiter().GetResult()!.Messages.Count == 10000, "Saved transcript failed readback.");
            Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(null);
            shell = new AppShell(); shell.ConfigurePageRefreshHost(pageWork); shell.InitializeUi(); CliTheme.Apply("Grape");
            var topology = new DeviceTopologyService(); topology.UpdateTopology("loopback-master", [new() { DeviceId = "loopback-peer", DeviceName = "Offline soak" }]);
            shell.AttachTreeServices(null, topology); shell.AttachRemoteEvents(null, topology); Pump();
            var cache = shell.Devices.RemoteTrees!;
            var view = Walk(shell.Chat.Root).OfType<TranscriptView>().Single();
            var entries = state.Messages.Select(message => new TranscriptRenderEntry(message.Role == "user" ? "You" : "Assistant", "", message.Content!,
                Terminal.Gui.Attribute.Make(Color.BrightMagenta, Color.Black), Terminal.Gui.Attribute.Make(Color.White, Color.Black), null, true)).ToArray();
            view.SetEntries(entries); view.MoveToEnd(); Pump();
            var attachment = Path.Combine(workspace, "soak attachment α.txt"); File.WriteAllText(attachment, "Offline draft lifecycle.");
            CheckAttachments(shell, attachment); view.SetEntries(entries); view.MoveToEnd(); Pump();
            CheckInputLoop(); Batch(workspace);
            _uiHelpers = Probes.Children();
            Require(_uiHelpers.Length <= 1 && _uiHelpers.All(child => OperatingSystem.IsWindows() && child.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)), "Unexpected child before worker probes: " + JsonSerializer.Serialize(_uiHelpers));
            Probes.Script(workspace, false); _scripts++; Probes.Script(workspace, true); _cancelledScripts++;
            link = new Loopback(); queue.BindPeer("loopback-peer", link.Client);
            RoundTrip(queue, link, cache, 0); link.CancelBlockedWrite(queue).GetAwaiter().GetResult(); _cancelledSends++; Close(queue, ref link);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Elapsed.Start(); TakeSample(cache, queue);
            File.WriteAllText(Path.Combine(_results, "soak-running.json"), JsonSerializer.Serialize(new { pid = Environment.ProcessId, startedUtc = DateTimeOffset.UtcNow, seconds, offlineOnly = true }, Json));
            var nextSample = Math.Min(30, Math.Max(1, seconds / 6)); var nextBatch = 5.0; var nextScript = 15.0;
            while (Elapsed.Elapsed.TotalSeconds < seconds)
            {
                stop.Token.ThrowIfCancellationRequested(); var cycle = Stopwatch.StartNew(); _cycles++;
                if (_cycles % 100 == 0)
                {
                    CheckInputLoop(); CheckAttachments(shell, attachment);
                    view.SetEntries(entries); view.MoveToEnd();
                }
                if (link == null) { link = new Loopback(); queue.BindPeer("loopback-peer", link.Client); _reconnects++; }
                RoundTrip(queue, link, cache, _cycles);
                if (_cycles % 8 == 0)
                    for (var i = 0; i < 64; i++) topology.UpdateTopology("loopback-master", [new() { DeviceId = "loopback-peer", DeviceName = "Offline soak " + i }]);
                if (_cycles % 4 == 0)
                {
                    var narrow = _cycles % 8 == 0; ((FakeDriver)Tui.Driver).SetBufferSize(narrow ? 50 : 80, narrow ? 20 : 25);
                    Tui.Top.Frame = new(0, 0, narrow ? 50 : 80, narrow ? 20 : 25);
                    Tui.Top.LayoutSubviews(); entries[^1] = entries[^1] with { Text = "Streaming update " + _cycles + ": **formatted** α 界" };
                    view.SetEntries(entries); view.MoveToEnd(); Require(view.TotalLineCount >= 10000, "Large transcript lost rows.");
                }
                Pump();
                if (_cycles % 12 == 0) { link.CancelBlockedWrite(queue).GetAwaiter().GetResult(); _cancelledSends++; Close(queue, ref link); }
                else if (_cycles % 5 == 0) Close(queue, ref link);
                if (Elapsed.Elapsed.TotalSeconds >= nextBatch) { Batch(workspace); nextBatch = Elapsed.Elapsed.TotalSeconds + 10; }
                if (Elapsed.Elapsed.TotalSeconds >= nextScript) { Probes.Script(workspace, false); _scripts++; Probes.Script(workspace, true); _cancelledScripts++; nextScript = Elapsed.Elapsed.TotalSeconds + 60; }
                if (Elapsed.Elapsed.TotalSeconds >= nextSample) { Close(queue, ref link); Pump(); TakeSample(cache, queue); nextSample += Math.Min(30, Math.Max(1, seconds / 6)); }
                _maxCycleMilliseconds = Math.Max(_maxCycleMilliseconds, cycle.ElapsedMilliseconds);
                Thread.Sleep(250);
            }
            Close(queue, ref link); Pump(); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); TakeSample(cache, queue);
            shell.Dispose(); shell = null; Drain(pageWork.DisposeAsync().AsTask()); queue.DisposeAsync().AsTask().GetAwaiter().GetResult(); Tui.Shutdown();
            ConfigDatabase.Instance.Dispose(); lease.Dispose(); lease = null;
            var backup = Path.Combine(root, "backup"); var restored = Path.Combine(root, "restored");
            CliProfileBackup.BackupAsync(profile, backup, default).GetAwaiter().GetResult(); CliProfileBackup.RestoreAsync(backup, restored, default).GetAwaiter().GetResult();
            using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(restored, "configcli.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                database.Open(); using var command = database.CreateCommand(); command.CommandText = "SELECT State FROM ConversationState WHERE Id='soak-large'";
                using var saved = JsonDocument.Parse((string)command.ExecuteScalar()!); Require(saved.RootElement.GetProperty("messages").GetArrayLength() == 10000, "Cold restore lost saved messages.");
            }
            var first = Samples[0]; var last = Samples[^1];
            Require(last.Handles - first.Handles <= 64, "Handle growth exceeds 64 after quiescent samples.");
            Require(last.Threads - first.Threads <= 32, "Thread growth exceeds 32 after quiescent samples.");
            Require(last.PrivateBytes - first.PrivateBytes <= 256L * 1024 * 1024, "Private byte growth exceeds 256 MiB.");
            Require(last.ManagedBytes - first.ManagedBytes <= 64L * 1024 * 1024, "Retained managed growth exceeds 64 MiB after final collection.");
            WriteResult("passed", null, seconds, true); return 0;
        }
        catch (Exception ex) { WriteResult(ex is OperationCanceledException ? "cancelled" : "failed", ex.ToString(), seconds, false); return ex is OperationCanceledException ? 130 : 1; }
        finally
        {
            Console.CancelKeyPress -= cancel;
            Close(queue, ref link); shell?.Dispose(); Drain(pageWork.DisposeAsync().AsTask()); queue.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Tui.MainLoop != null) Tui.Shutdown(); lease?.Dispose();
        }
    }
    private static void RoundTrip(CliSocketSendQueue queue, Loopback link, RemoteTreeCache cache, int cycle)
    {
        var tree = new TreeResponseEnvelope { SourceDeviceId = "loopback-peer", SessionId = "epoch-" + cycle / 25, Revision = cycle % 25,
            Snapshot = new() { Projects = [new() { Id = "project", Name = "Loopback project", Path = "/fixture", ThreadCount = 128 }], Threads = Enumerable.Range(0, 128).Select(i => new RemoteTreeThreadItem { Id = "chat-" + i, Name = "Chat " + i + " α 界", ProjectId = "project", ProjectPath = "/fixture" }).ToList() } };
        var text = JsonSerializer.Serialize(tree); var reply = link.RoundTrip(queue, text, cycle % 7 == 0).GetAwaiter().GetResult();
        Require(reply == text, "Loopback wire changed frame/order."); cache.ApplyTreeResponseForTest(JsonSerializer.Deserialize<TreeResponseEnvelope>(reply)!);
        Require(cache.GetView("loopback-peer").Threads.Count == 128, "Tree snapshot lost chats.");
        Require(cache.Retained.Peers <= 128 && cache.Retained.Bytes <= 64L * 1024 * 1024, "Tree retention exceeded budget.");
        _maxTreeBytes = Math.Max(_maxTreeBytes, cache.Retained.Bytes); Require(queue.Pending == (0, 0L, 0), "Socket frames survived completion.");
    }
    private static void Close(CliSocketSendQueue queue, ref Loopback? link)
    {
        if (link == null) return; queue.CloseAsync(link.Client).GetAwaiter().GetResult(); link.Dispose(); link = null;
        Require(queue.Pending == (0, 0L, 0), "Socket queue did not drain on disconnect.");
        Require(((IDictionary)typeof(CliSocketSendQueue).GetField("_senders", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue)!).Count == 0, "Disconnected socket writer retained.");
        Require(((IDictionary)typeof(CliSocketSendQueue).GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue)!).Count == 0, "Disconnected peer binding retained.");
    }
    private static void Batch(string workspace)
    {
        var config = new AppConfig { DefaultProvider = "soak", Llm = new() { Provider = "soak", Model = "offline" }, Providers = new() { ["soak"] = new() { Type = "mock", DefaultModel = "offline", Enabled = true } } };
        var app = new Host(config);
        try
        {
            using var output = new CliRunOutput("json", TextWriter.Null, TextWriter.Null);
            var options = CliCommandLine.Parse(["run", "Heartbeat " + _batches, "--cwd", workspace, "--read-only", "--max-requests", "4", "--timeout", "10"]);
            var result = app.RunBatchAsync(options, options.Prompt!, output, "soak-batch", default).GetAwaiter().GetResult(); Require(result.ExitCode == 0, "Batch turn failed: " + result.Error); _batches++;
        }
        finally { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
    private static void CheckInputLoop()
    {
        // Actual backported producer/consumer; synthetic reader, no native console claim.
        const int count = 1000;
        var read = 0; var received = 0;
        var packets = Enumerable.Range(0, 26).Select(i => InputLoop.Packet((char)('a' + i))).ToArray();
        using var loop = new InputLoop(() =>
        {
            var index = read++;
            Thread.Yield();
            return index < count ? packets[index % 26] : null;
        }, packet =>
        {
            Require(InputLoop.Character(packet) == (char)('a' + received % 26), "Input lost order or duplicated a key.");
            received++;
        });
        try
        {
            var deadline = Stopwatch.StartNew();
            while (received < count && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (loop.Driver.EventsPending(false)) loop.Main.MainIteration();
                else Thread.Yield();
                Require(!loop.Worker.IsFaulted, "Input worker faulted: " + loop.Worker.Exception);
            }
            Require(received == count, "Input delivery stalled.");
            _inputLoopChecks++; _inputKeys += received;
        }
        finally
        {
            loop.Dispose();
            loop.Worker.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
    }
    private static void TakeSample(RemoteTreeCache cache, CliSocketSendQueue queue)
    {
        using var process = Process.GetCurrentProcess(); process.Refresh(); var children = Probes.Children();
        var unexpected = children.Where(child => !_uiHelpers.Contains(child)).ToArray(); Require(unexpected.Length == 0, "Child process survived quiescent measurement: " + JsonSerializer.Serialize(unexpected));
        var sample = new Sample(Elapsed.Elapsed.TotalSeconds, GC.GetTotalMemory(false), process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount, process.Threads.Count, children.Length, unexpected.Length, cache.Retained.Peers, cache.Retained.Bytes, queue.Pending.Frames, queue.Pending.Bytes);
        Samples.Add(sample); File.AppendAllText(Path.Combine(_results, "soak-metrics.jsonl"), JsonSerializer.Serialize(sample, Json) + "\n");
        var temporary = Path.Combine(_results, "soak-progress.tmp"); File.WriteAllText(temporary, JsonSerializer.Serialize(new { pid = Environment.ProcessId, status = "running", cycles = _cycles, batches = _batches, scripts = _scripts, cancelledScripts = _cancelledScripts, reconnects = _reconnects, seconds = sample.Seconds }, Json)); File.Move(temporary, Path.Combine(_results, "soak-progress.json"), true);
    }
    private static void WriteResult(string status, string? error, int seconds, bool backup)
    {
        var product = typeof(Host).Assembly.Location;
        var serialized = JsonSerializer.Serialize(new { version = 1, status, error, requestedSeconds = seconds, elapsedSeconds = Elapsed.Elapsed.TotalSeconds, offlineOnly = true, fakeDriver = true, mockProvider = true, realPeerCalls = 0,
            productSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(product))), databaseSynchronous = _databaseSynchronous, cycles = _cycles, batches = _batches, scripts = _scripts, cancelledScripts = _cancelledScripts, reconnects = _reconnects, cancelledSends = _cancelledSends, inputLoopChecks = _inputLoopChecks, inputKeys = _inputKeys, attachmentChecks = _attachmentChecks, syntheticInputReader = true, savedMessages = 10000, coldRestoreVerified = backup, maxTreeBytes = _maxTreeBytes, maxCycleMilliseconds = _maxCycleMilliseconds, samples = Samples.Count,
            initialUiHelpers = _uiHelpers, limits = new { handleGrowth = 64, threadGrowth = 32, privateByteGrowth = 256L * 1024 * 1024, retainedManagedGrowth = 64L * 1024 * 1024 }, scope = "Offline batch/widget/loopback/worker/profile acceptance; not real-provider, mixed-peer, native-terminal, full RPC, power-loss or OS matrix certification." }, Json);
        File.WriteAllText(Path.Combine(_results, "soak-result.json"), serialized);
        File.WriteAllText(Path.Combine(_results, "soak-progress.json"), serialized);
        var running = Path.Combine(_results, "soak-running.json"); if (File.Exists(running)) File.Delete(running);
    }
    private static void Pump() { for (var i = 0; i < 4; i++) Tui.MainLoop?.MainIteration(); Tui.Top?.LayoutSubviews(); if (Tui.Top != null) Tui.Top.Redraw(Tui.Top.Bounds); }
    private static void CheckAttachments(AppShell shell, string file)
    {
        shell.Chat.ShowAttachmentManager(); Pump();
        var dialog = shell.Chat.ForegroundModalView as Dialog ?? throw new InvalidOperationException("Attachment manager did not open.");
        var path = Walk(dialog).OfType<TextField>().Single(); var list = Walk(dialog).OfType<ListView>().Single();
        Require(path.HasFocus, "Attachment path lost initial focus."); path.Text = file;
        var add = Walk(dialog).OfType<Button>().Single(item => item.Text.ToString() == "Add");
        add.SetFocus(); add.ProcessKey(new(Key.Enter, new())); Pump();
        Require(list.Source.ToList().Count == 1, "Attachment draft did not retain the selected file.");
        foreach (var label in new[] { "Clear", "Close" })
        {
            var button = Walk(dialog).OfType<Button>().Single(item => item.Text.ToString() == label);
            button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump();
            if (label == "Clear") Require(list.Source.ToList().Count == 0, "Attachment clear retained files.");
        }
        Require(!shell.Chat.HasModalUi, "Attachment manager retained its overlay after Close."); _attachmentChecks++;
    }
    private static void Drain(Task task) { var watch = Stopwatch.StartNew(); while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(15)) { Pump(); Thread.Sleep(5); } task.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(); }
    private static IEnumerable<View> Walk(View root) { foreach (var child in root.Subviews) { yield return child; foreach (var next in Walk(child)) yield return next; } }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
