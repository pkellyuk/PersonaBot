using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class PermissionPolicyTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private string? _policy = PermissionOverride.None;
    private bool _readFails;
    public PermissionPolicyTests()
    {
        Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi();
        _shell.Chat.ConfigurePermissionPolicy(() => _readFails ? throw new IOException("Fixture settings read failure") : _policy);
        Pump(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
    private static void Click(View parent, string text)
    {
        var button = Find(parent).OfType<Button>().Single(button => button.Text.ToString() == text);
        button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump();
    }
    private Dialog Permission => Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Permission Request");
    private void SetPolicy(string? policy) { _policy = policy; _shell.Chat.RefreshPermissionPolicy(); Pump(); }
    private async Task Deny(Task<bool> request, bool hasFullButton)
    {
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Permission Request"));
        Assert.Equal(hasFullButton, Find(Permission).OfType<Button>().Any(button => button.Text.ToString() == "Full Permission"));
        Click(Permission, "Deny"); Assert.False(await request.WaitAsync(TimeSpan.FromSeconds(3))); Pump();
    }

    [Theory]
    [InlineData("none", false, false)]
    [InlineData("none", true, true)]
    [InlineData("ask", false, false)]
    [InlineData("ask", true, false)]
    [InlineData("all", false, true)]
    [InlineData("all", true, true)]
    [InlineData("unknown", true, true)]
    [InlineData(" ALL ", false, true)]
    public async Task Foreground_permission_uses_settings_before_the_saved_chat_flag(string policy, bool full, bool auto)
    {
        _shell.Chat.RestoreLocalPermissionMode(full); SetPolicy(policy);
        var request = _shell.Chat.RequestPermissionAsync("Offline policy fixture");
        if (auto) { Until(() => request.IsCompleted); Assert.True(await request); Assert.False(_shell.Chat.HasModalUi); }
        else await Deny(request, policy == "none");
        Assert.Equal(full, _shell.Chat.FullPermissionMode);
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("all")]
    public void Settings_owned_status_disables_the_chat_toggle_without_changing_its_saved_flag(string policy)
    {
        _shell.Chat.RestoreLocalPermissionMode(true); SetPolicy(policy);
        var status = Tui.Top.Subviews.OfType<Automaton.Cli.Shell.StatusBar>().Single();
        var button = Find(status).OfType<Button>().Single(item => item.Text.ToString()!.StartsWith("Perm:"));
        Assert.False(button.Enabled); Assert.Equal(policy == "all" ? "Perm: ALL*" : "Perm: ASK*", button.Text.ToString());
        _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode); Assert.True(_shell.Chat.FullPermissionMode);
        SetPolicy("none"); Assert.True(button.Enabled); Assert.Equal("Perm: FULL", button.Text.ToString());
        _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode); Assert.False(_shell.Chat.FullPermissionMode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forwarded_peer_permission_never_uses_local_all_or_full(bool full)
    {
        _shell.Chat.RestoreLocalPermissionMode(full); SetPolicy("all");
        await Deny(_shell.Chat.RequestPermissionAsync("Peer-owned request", allowAutoApproval: false), false);
        Assert.Equal(full, _shell.Chat.FullPermissionMode);
    }

    [Fact]
    public async Task Peer_view_owns_status_and_blocks_local_approval_until_a_local_chat_is_restored()
    {
        _shell.Chat.RestoreLocalPermissionMode(true); SetPolicy("all"); _shell.Chat.SetPeerPermissionOwner(true); Pump();
        Assert.Equal("Perm: PEER", _shell.Chat.PermissionModeLabel); Assert.False(_shell.Chat.CanTogglePermission);
        await Deny(_shell.Chat.RequestPermissionAsync("Peer view still requires an explicit answer"), false);
        _shell.Chat.RestoreLocalPermissionMode(false); Pump(); Assert.False(_shell.Chat.FullPermissionMode);
        Assert.Equal("Perm: ALL*", _shell.Chat.PermissionModeLabel);
        var local = _shell.Chat.RequestPermissionAsync("Local after peer"); Until(() => local.IsCompleted); Assert.True(await local);
    }

    [Fact]
    public async Task Failed_policy_read_prompts_even_after_all_and_full_then_recovers_on_the_next_request()
    {
        _shell.Chat.RestoreLocalPermissionMode(true); SetPolicy("all"); _readFails = true;
        var request = _shell.Chat.RequestPermissionAsync("Read failure fixture");
        await Deny(request, false); Assert.Equal("Perm: ASK!", _shell.Chat.PermissionModeLabel);
        Assert.False(_shell.Chat.CanTogglePermission); Assert.True(_shell.Chat.FullPermissionMode);
        _readFails = false; _policy = "none";
        var recovered = _shell.Chat.RequestPermissionAsync("Recovered policy fixture"); Until(() => recovered.IsCompleted);
        Assert.True(await recovered); Assert.Equal("Perm: FULL", _shell.Chat.PermissionModeLabel);
    }

    [Fact]
    public async Task Settings_changed_while_prompt_is_open_prevent_a_stale_full_permission_action()
    {
        var request = _shell.Chat.RequestPermissionAsync("Pending policy fixture");
        Until(() => _shell.Chat.HasModalUi); var dialog = Permission; SetPolicy("ask");
        Click(dialog, "Full Permission"); Assert.False(request.IsCompleted); Assert.False(_shell.Chat.FullPermissionMode);
        Click(dialog, "Allow"); Assert.True(await request.WaitAsync(TimeSpan.FromSeconds(3))); Pump();
        await Deny(_shell.Chat.RequestPermissionAsync("The next request must still ask"), false);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("none")]
    [InlineData("custom-legacy")]
    public void Permission_settings_are_drafts_and_no_op_saves_preserve_legacy_text(string original)
    {
        var config = CliConfigurationEditTests.Configuration(); config.PermissionOverride = original;
        var form = new SettingsDialog(config, new(), new(), "isolated-profile.db"); var view = form.BuildView(); Tui.Top.Add(view); Pump();
        Click(view, "Save"); Assert.Equal(original, form.Result!.Config!.PermissionOverride);
        var choices = Field<RadioGroup>(form, "_permissionOverrideOptions"); choices.SelectedItem = original == "all" ? 1 : 2;
        Click(view, "Save"); Assert.Equal(original == "all" ? "ask" : "all", form.Result!.Config!.PermissionOverride);
        Assert.Equal(original, config.PermissionOverride); Click(view, "Close"); Assert.Null(form.Result);
    }

    [Theory]
    [InlineData("Permissions", "_permissionOverrideOptions")]
    [InlineData("Connection", "_remoteModeRadioGroup")]
    [InlineData("Logging", "_syslogSeverityRadioGroup")]
    public void Settings_radio_choices_accept_arrows_and_Enter_without_submitting_the_form(string category, string field)
    {
        var form = new SettingsDialog(CliConfigurationEditTests.Configuration(), new(), new(), "isolated-profile.db");
        var view = form.BuildView(); Tui.Top.Add(view); Pump();
        var tabs = Find(view).OfType<TabView>().Single(); tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == category); Pump();
        if (category == "Logging")
        {
            var enabled = Field<CheckBox>(form, "_syslogEnabledCheckBox"); enabled.SetFocus();
            Tui.Top.ProcessKey(new(Key.Enter, new())); Pump(); Assert.True(enabled.Checked); Assert.Null(form.Result);
        }
        var radio = Field<RadioGroup>(form, field); radio.SelectedItem = 0; radio.SetFocus();
        Tui.Top.ProcessKey(new(Key.CursorDown, new())); Tui.Top.ProcessKey(new(Key.Enter, new())); Pump();
        Assert.Equal(1, radio.SelectedItem); Assert.Null(form.Result); Assert.True(radio.HasFocus);
        Tui.Top.ProcessKey(new(Key.CursorUp, new())); Tui.Top.ProcessKey(new(Key.Enter, new())); Pump();
        Assert.Equal(0, radio.SelectedItem); Assert.Null(form.Result);
    }

    [Fact]
    public async Task Application_reads_this_profiles_saved_policy_live_and_snapshots_the_underlying_chat_flag()
    {
        var db = ConfigDatabase.Instance;
        var saved = db.Query("SELECT Value FROM Config WHERE Key='app_config'").FirstOrDefault()?["Value"] as string;
        var config = CliConfigurationEditTests.Configuration(); config.PermissionOverride = "none";
        var service = new ConfigService();
        try
        {
            service.SaveConfig(config); await using var app = new CliApplication(config); app.ConfigurePermissionPolicy(_shell.Chat);
            _shell.Chat.RestoreLocalPermissionMode(true);
            var external = service.LoadConfig(); external.PermissionOverride = "ask"; service.SaveConfig(external);
            await Deny(_shell.Chat.RequestPermissionAsync("External profile change"), false);
            var form = new SettingsDialog(config, new(), new(), "isolated-profile.db"); var view = form.BuildView(); Tui.Top.Add(view); Pump();
            Field<RadioGroup>(form, "_permissionOverrideOptions").SelectedItem = 2; Click(view, "Save");
            Assert.Equal("ask", form.Result!.OriginalConfig!.PermissionOverride);
            typeof(CliApplication).GetMethod("ApplyUpdatedConfig", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(app, [form.Result!.Config, form.Result.OriginalConfig, null]);
            Tui.Top.Remove(view); view.Dispose(); _shell.Chat.RefreshPermissionPolicy(); Pump();
            var approved = _shell.Chat.RequestPermissionAsync("Saved all policy"); Until(() => approved.IsCompleted); Assert.True(await approved);
            var state = (ConversationState)typeof(CliApplication).GetMethod("CreateConversationState", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(app, [new ToolContext { SessionId = Guid.NewGuid().ToString() }])!;
            Assert.True(state.FullPermissionMode); Assert.Equal("all", service.LoadConfig().PermissionOverride);
            _shell.Chat.RestoreLocalPermissionMode(false);
            state = (ConversationState)typeof(CliApplication).GetMethod("CreateConversationState", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(app, [new ToolContext()])!;
            Assert.False(state.FullPermissionMode); // A different local chat starts in ASK.
        }
        finally
        {
            db.Execute("DELETE FROM Config WHERE Key='app_config'");
            if (saved != null) db.Execute("INSERT INTO Config(Key,Value,UpdatedAt) VALUES ('app_config',@value,@at)", new SqliteParameter("@value", saved), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
        }
    }

    [Fact]
    public async Task Idle_permission_toggle_is_durable_and_local_chat_switches_restore_their_own_flags()
    {
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "permission-switch-" + Guid.NewGuid().ToString("N"))).FullName;
        var workspace = new CliWorkspaceService(); var project = workspace.AddProject(folder);
        try
        {
            var first = await workspace.CreateChatAsync(project.Id, "Permission first");
            var second = await workspace.CreateChatAsync(project.Id, "Permission second");
            await using var app = new CliApplication(CliConfigurationEditTests.Configuration()); var context = new ToolContext();
            app.ConfigurePermissionPersistence(_shell.Chat, context);
            async Task Open(string id) => await (Task<IAIProvider>)typeof(CliApplication).GetMethod("SwitchToSavedChatAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(app, [_shell.Chat, context, id])!;
            await Open(first.StateId); Assert.False(_shell.Chat.FullPermissionMode);
            _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
            await _shell.Chat.PermissionModeSaveCompletion.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
            Assert.True(_shell.Chat.FullPermissionMode);
            Assert.True((await new CliConversationPersistence(first.StateId).LoadStateAsync())!.FullPermissionMode);
            await Open(second.StateId); Assert.False(_shell.Chat.FullPermissionMode);
            Assert.False((await new CliConversationPersistence(second.StateId).LoadStateAsync())!.FullPermissionMode);
            await Open(first.StateId); Assert.True(_shell.Chat.FullPermissionMode);
            _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
            await _shell.Chat.PermissionModeSaveCompletion.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
            Assert.False((await new CliConversationPersistence(first.StateId).LoadStateAsync())!.FullPermissionMode);
        }
        finally { ConfigDatabase.Instance.DeleteProject(project.Id); }
    }

    [Fact]
    public async Task Failed_idle_permission_save_does_not_grant_full_or_overwrite_a_concurrent_chat()
    {
        var id = "permission-conflict-" + Guid.NewGuid().ToString("N");
        var stale = new CliConversationPersistence(id); await stale.LoadStateAsync();
        var newer = new CliConversationPersistence(id); await newer.LoadStateAsync();
        await newer.SaveStateAsync(new ConversationState { SessionId = id, Messages = [new Message { Role = "user", Content = "Concurrent content" }] });
        await using var app = new CliApplication(CliConfigurationEditTests.Configuration());
        typeof(CliApplication).GetField("_persistenceService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, stale);
        app.ConfigurePermissionPersistence(_shell.Chat, new ToolContext { SessionId = id });
        _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
        await _shell.Chat.PermissionModeSaveCompletion.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
        Assert.False(_shell.Chat.FullPermissionMode); Assert.True(_shell.Chat.CanTogglePermission);
        var saved = (await new CliConversationPersistence(id).LoadStateAsync())!;
        Assert.False(saved.FullPermissionMode); Assert.Equal("Concurrent content", Assert.Single(saved.Messages).Content);
    }

    [Fact]
    public async Task Busy_turn_or_switch_refuses_an_idle_permission_change_without_changing_the_flag()
    {
        await using var app = new CliApplication(CliConfigurationEditTests.Configuration());
        app.ConfigurePermissionPersistence(_shell.Chat, new ToolContext());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = Field<CliTurnCoordinator>(app, "_turns").TryActivateAsync(async () => { entered.SetResult(); await release.Task; }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
            await _shell.Chat.PermissionModeSaveCompletion.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
            Assert.False(_shell.Chat.FullPermissionMode); Assert.True(_shell.Chat.CanTogglePermission);
        }
        finally { release.TrySetResult(); Assert.True(await busy); }
    }

    [Fact]
    public async Task Shutdown_cancels_a_permission_save_waiting_for_another_conversation_owner()
    {
        var id = "permission-wait-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(id); await persistence.LoadStateAsync();
        await using var app = new CliApplication(CliConfigurationEditTests.Configuration());
        typeof(CliApplication).GetField("_persistenceService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, persistence);
        app.ConfigurePermissionPersistence(_shell.Chat, new ToolContext { SessionId = id });
        using var otherOwner = await ConversationExecutionGate.EnterAsync(id, default);
        _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
        var coordinator = Field<CliTurnCoordinator>(app, "_turns");
        Until(() => Field<SemaphoreSlim>(coordinator, "_gate").CurrentCount == 0);
        Assert.False(_shell.Chat.PermissionModeSaveCompletion.IsCompleted);
        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        await _shell.Chat.PermissionModeSaveCompletion.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
        Assert.False(_shell.Chat.FullPermissionMode);
    }
}
