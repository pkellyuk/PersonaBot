using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class HostedWorkerBindingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Hosted_worker_captures_resolved_parent_instead_of_viewer_or_stale_saved_model(bool substituted, bool full)
    {
        await using var fixture = await Fixture.Create(substituted, full);
        var original = fixture.Viewer.Messages.ToArray();
        fixture.AfterBind = () => { fixture.Config.Providers["hosted"].BaseUrl = "https://changed.invalid"; fixture.Config.Llm.MaxTokens = 999; fixture.Config.Llm.Temperature = 0.9; };
        await fixture.Send(); var worker = Assert.Single(fixture.Workers.ForOwner(new(fixture.State)));
        fixture.Record(worker); Assert.True(worker.IsRunning); Assert.Equal(0, fixture.Bindings.Count);
        Assert.Throws<InvalidOperationException>(() => fixture.App.CaptureWorkerParent(fixture.CapturedContext!));
        Assert.DoesNotContain("background_worker", fixture.App.HostedWorkerSchemas(fixture.CapturedContext!, new() { ["background_worker"] = new() }));
        fixture.Release.SetResult(); await fixture.Workers.WaitAsync(worker.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync();
        Assert.Equal("hosted", saved!.SelectedProviderKey); Assert.Equal(substituted ? "default-hosted-model" : "chosen-hosted-model", saved.SelectedModelId);
        Assert.Equal(saved.SelectedModelId, fixture.Host.Model); Assert.Equal(saved.SelectedModelId, fixture.Child.Model);
        Assert.Equal(full, saved.FullPermissionMode); Assert.Equal(fixture.Folder, saved.Directory);
        Assert.DoesNotContain(saved.Messages, message => message.Content.Contains("Private"));
        Assert.Contains("Hosted original instructions", saved.Messages[0].Content);
        Assert.Equal("https://hosted.invalid", fixture.ChildFactory.Options!.BaseUrl);
        Assert.Equal(91, fixture.Host.Cap); Assert.Equal(91, fixture.Child.Cap); Assert.Equal(0.2, fixture.Host.Temperature); Assert.Equal(0.2, fixture.Child.Temperature);
        Assert.Equal(original, fixture.Viewer.Messages); Assert.True(fixture.Host.OfferedWorkers); Assert.False(fixture.Child.OfferedWorkers);
        var report = Assert.Single(new CliWorkerReports(ConfigDatabase.Instance).ForOwner(worker.Owner)); Assert.Equal(worker.Id, report.Id);
        Assert.Null(fixture.App.PeekWorkerReport(fixture.Viewer));
    }

    [Theory]
    [InlineData("Allow")]
    [InlineData("Deny")]
    [InlineData("Stop worker")]
    public async Task Hosted_child_permission_outlives_parent_request_and_keeps_its_own_stop_owner(string answer)
    {
        await using var fixture = await Fixture.Create(false, false); fixture.Child.Permission = true; fixture.Release.SetResult();
        using var foreground = new CancellationTokenSource(); fixture.Shell.Chat.SetModelCancellation(foreground);
        var original = fixture.Viewer.Messages.ToArray(); await fixture.Send();
        var worker = Assert.Single(fixture.Workers.ForOwner(new(fixture.State))); fixture.Record(worker);
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Worker Permission"));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Worker Permission");
        Assert.Contains(fixture.State, Find(dialog).OfType<Label>().Single().Text.ToString());
        var button = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == answer);
        button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump();
        await fixture.Workers.WaitAsync(worker.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(answer == "Allow" ? 1 : 0, fixture.Tool.Effects); Assert.False(foreground.IsCancellationRequested); Assert.Equal(original, fixture.Viewer.Messages);
        if (answer == "Stop worker") Assert.Equal(CliWorkerStatus.Stopped, Assert.Single(fixture.Workers.ForOwner(worker.Owner)).Status);
        Assert.Equal(0, fixture.Bindings.Count);
    }

    [Fact]
    public async Task Hosted_binding_is_released_when_the_parent_model_is_cancelled()
    {
        await using var fixture = await Fixture.Create(false, false); using var stop = new CancellationTokenSource();
        fixture.Host.Generate = async (_, token) => { stop.Cancel(); await Task.Delay(Timeout.Infinite, token); return new(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Send(stop.Token));
        Assert.Equal(0, fixture.Bindings.Count); Assert.Empty(fixture.Workers.ForOwner(new(fixture.State)));
    }

    [Fact]
    public async Task Failed_initial_parent_save_does_not_admit_a_hosted_worker_binding()
    {
        await using var fixture = await Fixture.Create(false, false); var bound = false; fixture.AfterBind = () => bound = true;
        fixture.Host.Generate = (_, _) => Task.FromResult(new AIResponse { Text = "No worker offered" });
        var trigger = "cli_hosted_worker_save_failure_" + Guid.NewGuid().ToString("N");
        ConfigDatabase.Instance.Execute($"CREATE TRIGGER {trigger} BEFORE UPDATE ON ConversationState WHEN NEW.Id='{fixture.State}' BEGIN SELECT RAISE(ABORT,'Fixture parent save failed'); END");
        try
        {
            await fixture.Send(); Assert.False(bound); Assert.False(fixture.Host.OfferedWorkers);
            Assert.Equal(0, fixture.Bindings.Count); Assert.Empty(fixture.Workers.ForOwner(new(fixture.State)));
        }
        finally { ConfigDatabase.Instance.Execute($"DROP TRIGGER {trigger}"); }
    }

    [Fact]
    public void Binding_accepts_operation_token_copies_but_not_other_states_projects_sessions_or_histories()
    {
        var bindings = new CliHostedWorkerBindings(); var context = Context("parent"); var parent = Parent("parent");
        var lease = bindings.Bind(context, parent)!; Assert.True(bindings.TryGet(context.WithCancellation(default), out _));
        var other = context.WithCancellation(default); other.ConversationStateId = "other"; Assert.False(bindings.TryGet(other, out _));
        other = context.WithCancellation(default); other.ProjectId = "other"; Assert.False(bindings.TryGet(other, out _));
        other = context.WithCancellation(default); other.SessionId = "other"; Assert.False(bindings.TryGet(other, out _));
        other = context.WithCancellation(default); other.Messages = [.. context.Messages]; Assert.False(bindings.TryGet(other, out _));
        lease.Dispose(); lease.Dispose(); Assert.Equal(0, bindings.Count); Assert.False(bindings.TryGet(context, out _));
    }

    [Fact]
    public void Binding_admission_is_bounded_and_releases_capacity_on_disposal()
    {
        var bindings = new CliHostedWorkerBindings(); var leases = new List<IDisposable>();
        for (var i = 0; i < CliHostedWorkerBindings.MaximumActive; i++) leases.Add(bindings.Bind(Context("parent-" + i), Parent("parent-" + i))!);
        Assert.Null(bindings.Bind(Context("overflow"), Parent("overflow"))); Assert.Equal(CliHostedWorkerBindings.MaximumActive, bindings.Count);
        leases[0].Dispose(); leases.Add(bindings.Bind(Context("next"), Parent("next"))!);
        Assert.Equal(CliHostedWorkerBindings.MaximumActive, bindings.Count); foreach (var lease in leases) lease.Dispose(); Assert.Equal(0, bindings.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Optional_host_hook_freezes_runtime_controls_and_default_runner_keeps_its_existing_behavior(bool observe)
    {
        var state = "optional-host-hook-" + Guid.NewGuid().ToString("N");
        var config = new AppConfig { DefaultProvider = "hosted", Llm = new() { Provider = "hosted", Model = "model", MaxTokens = 91, Temperature = 0.2 },
            Providers = new() { ["hosted"] = new() { Type = "mock", DefaultModel = "model" } } };
        var provider = new TestProvider(); var disposed = false; HostedConversationTurnBinding? captured = null;
        Func<ToolContext, HostedConversationTurnBinding, IDisposable?>? bind = observe ? (_, value) => { captured = value; return new Scope(() => disposed = true); } : null;
        var runner = new RemoteConversationService(new ConversationTurnProcessor(provider, new ToolRegistry(), config.Llm, config),
            new() { ContextLimitTokens = 32768 }, new Factory(provider), config, config.Llm, enforceToolUseGrounding: false,
            filterToolSchemas: (_, schemas) => { config.Llm.MaxTokens = 204; config.Llm.Temperature = 0.6; return schemas; }, bindTurn: bind);
        try
        {
            await runner.SendMessageAsync(state, "Fixture", Environment.CurrentDirectory, "Explain a concept");
            Assert.Equal(observe ? 91 : 204, provider.Cap); Assert.Equal(observe ? 0.2 : 0.6, provider.Temperature);
            Assert.Equal(observe, disposed); if (observe) Assert.Equal(91, captured!.RuntimeSettings.MaxTokens); else Assert.Null(captured);
        }
        finally { new ConversationPersistenceService(state).DeleteStateAndArchives(); }
    }

    [Fact]
    public void Concurrent_binding_records_do_not_cross_sessions_and_configuration_is_detached()
    {
        var bindings = new CliHostedWorkerBindings(); var first = Context("same-parent"); var second = Context("same-parent");
        first.SessionId = "first"; second.SessionId = "second";
        var config = new AppConfig { Llm = new() { MaxTokens = 100 } };
        using var firstLease = bindings.Bind(first, Parent("same-parent") with { Model = "first-model", Configuration = config });
        using var secondLease = bindings.Bind(second, Parent("same-parent") with { Model = "second-model", Configuration = config });
        config.Llm.MaxTokens = 999;
        Assert.True(bindings.TryGet(first, out var capturedFirst)); Assert.True(bindings.TryGet(second, out var capturedSecond));
        Assert.Equal("first-model", capturedFirst.Model); Assert.Equal("second-model", capturedSecond.Model);
        Assert.Equal(100, capturedFirst.Configuration!.Llm.MaxTokens); Assert.Equal(100, capturedSecond.Configuration!.Llm.MaxTokens);
        firstLease!.Dispose(); Assert.False(bindings.TryGet(first, out _)); Assert.True(bindings.TryGet(second, out _));
    }

    private sealed class Scope(Action stop) : IDisposable { public void Dispose() => stop(); }

    [Fact]
    public void Original_host_constructor_signature_remains_available_without_a_binding_hook()
    {
        var provider = new TestProvider(); var config = new AppConfig();
        var constructor = typeof(RemoteConversationService).GetConstructors().Single(candidate => candidate.GetParameters().Length == 10);
        var runner = constructor.Invoke([new ConversationTurnProcessor(provider, new ToolRegistry(), config.Llm, config),
            new ConversationCompressionSettings(), new Factory(provider), config, config.Llm, 80, 12, true, null, null]);
        Assert.Null(typeof(RemoteConversationService).GetField("_bindTurn", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runner));
    }
    private static ToolContext Context(string id) => new() { ConversationStateId = id, SessionId = id, Directory = Environment.CurrentDirectory };
    private static CliWorkerParent Parent(string id) => new(new(id), id, Environment.CurrentDirectory, "", "hosted", "model", null, false, true, "Instructions");
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
        internal readonly string State = "hosted-worker-parent-" + Guid.NewGuid().ToString("N");
        internal readonly string Folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "hosted-worker", Guid.NewGuid().ToString("N"))).FullName;
        internal readonly AppShell Shell = new(); internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TestProvider Host = new() { IsParent = true }; internal readonly TestProvider Child = new(); internal readonly PermissionProbe Tool = new();
        internal readonly CliToolRegistry Registry = new(); private readonly List<CliWorkerSnapshot> _jobs = [];
        internal CliApplication App = null!; internal ToolContext Viewer = null!; internal RemoteConversationService Service = null!;
        internal AppConfig Config = null!; internal Factory ChildFactory = null!; internal ToolContext? CapturedContext; internal Action? AfterBind;
        internal CliWorkers Workers => Field<CliWorkers>(App, "_workers"); internal CliHostedWorkerBindings Bindings => Field<CliHostedWorkerBindings>(App, "_hostedWorkerBindings");
        private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
        internal static async Task<Fixture> Create(bool substituted, bool full)
        {
            var fixture = new Fixture(); Tui.Init(new FakeDriver()); fixture.Shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(fixture._previous);
            fixture.App = new(new AppConfig { DefaultProvider = "viewer", Llm = new() { Provider = "viewer", Model = "viewer-model", MaxTokens = 71 },
                Providers = new() { ["viewer"] = new() { Type = "mock", DefaultModel = "viewer-model" } } });
            fixture.Viewer = Context("viewer-state"); fixture.Viewer.Messages = [new() { Role = "user", Content = "Unrelated viewer" }];
            fixture.Shell.Chat.RestoreLocalPermissionMode(!full);
            fixture.Child.Gate = fixture.Release.Task; fixture.ChildFactory = new(fixture.Child);
            fixture.App.ConfigureWorkers(fixture.Shell.Chat, fixture.Viewer, fixture.Registry, fixture.ChildFactory);
            fixture.Config = new() { DefaultProvider = "hosted", Llm = new() { Provider = "hosted", Model = "default-hosted-model", MaxTokens = 91, Temperature = 0.2, ContextLimitTokens = 32768 },
                PermissionOverride = "ask", Providers = new() { ["hosted"] = new() { Type = "mock", IsCloud = true, DefaultModel = "default-hosted-model", BaseUrl = "https://hosted.invalid", MaxContextTokens = 32768 } } };
            fixture.Shell.Chat.ConfigurePermissionPolicy(() => fixture.Config.PermissionOverride);
            var services = Field<ServiceProvider>(fixture.App, "_serviceProvider");
            await fixture.Registry.RegisterAsync(services.GetServices<ITool>().Single(tool => tool.Id == "background_worker"));
            await fixture.Registry.RegisterAsync(fixture.Tool);
            var persistence = new CliConversationPersistence(fixture.State); await persistence.LoadStateAsync();
            Assert.True(await persistence.SaveStateAsync(new() { SessionId = fixture.State, Directory = fixture.Folder, Worktree = fixture.Folder,
                FullPermissionMode = full, SelectedProviderKey = substituted ? "missing-provider" : "hosted", SelectedModelId = substituted ? "stale-model" : "chosen-hosted-model",
                Messages = [new() { Id = "instructions", Role = "system", Content = "Hosted original instructions\n\n[Compressed conversation summary]\nPrivate older history" },
                    new() { Id = "private-user", Role = "user", Content = "Private parent history" }] }));
            fixture.Service = new(new ConversationTurnProcessor(fixture.Host, fixture.Registry, fixture.Config.Llm, fixture.Config), new() { ContextLimitTokens = 32768 },
                new Factory(fixture.Host), fixture.Config, fixture.Config.Llm, maxToolRoundTripsPerUserMessage: 4, maxRoundTripBudgetRefills: 0,
                enforceToolUseGrounding: false, filterToolSchemas: fixture.App.HostedWorkerSchemas,
                bindTurn: (context, binding) => { fixture.CapturedContext = context; var lease = fixture.App.BindHostedWorkerTurn(context, binding); fixture.AfterBind?.Invoke(); return lease; });
            return fixture;
        }
        internal Task<RemoteConversationTranscript> Send(CancellationToken token = default) => Service.SendMessageAsync(State, "Hosted parent", Folder, "Explain a concept", token);
        internal void Record(CliWorkerSnapshot worker) => _jobs.Add(worker);
        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult(); await App.DisposeAsync(); Shell.Dispose();
            foreach (var worker in _jobs) { new ConversationPersistenceService(worker.StateId).DeleteStateAndArchives(); ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", new SqliteParameter("@id", worker.Id)); }
            new ConversationPersistenceService(State).DeleteStateAndArchives(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous);
        }
    }
    private sealed class Factory(TestProvider model) : IProviderFactory
    {
        internal ProviderConfig? Options;
        public IAIProvider CreateProvider(string providerId, ProviderConfig config) { Options = CliConfigurationEdit.Clone(config); return model; }
    }
    private sealed class TestProvider : IAIProvider
    {
        internal bool IsParent, Permission, OfferedWorkers; internal int Calls; internal string? Model; internal int? Cap; internal double? Temperature;
        internal Task? Gate; internal Func<int, CancellationToken, Task<AIResponse>>? Generate;
        public string Id => "fixture";
        public async Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            Calls++; Model = model; Cap = maxTokens; Temperature = temperature; OfferedWorkers = tools.ContainsKey("background_worker");
            if (Generate != null) return await Generate(Calls, cancellationToken);
            if (Gate != null) await Gate.WaitAsync(cancellationToken);
            if (IsParent && Calls == 1) return new() { ToolCalls = [new() { Id = "start-child", Tool = "background_worker", Arguments = "{\"action\":\"start\",\"title\":\"Hosted child\",\"brief\":\"Explain a concept\"}" }] };
            if (Permission && Calls == 1) return new() { ToolCalls = [new() { Id = "permission-child", Tool = "hosted_permission_probe", Arguments = "{}" }] };
            return new() { Text = "Concept report" };
        }
    }
    private sealed class PermissionProbe : ITool
    {
        internal int Effects; public string Id => "hosted_permission_probe"; public string Description => "Fixture permission"; public JsonSchema Parameters => new();
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        { await context.AskPermissionCallback!(new() { Permission = "fixture" }); Effects++; return new() { Output = "Fixture permitted" }; }
    }
}
