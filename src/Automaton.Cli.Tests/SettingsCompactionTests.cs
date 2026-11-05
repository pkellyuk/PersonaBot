using System.Reflection;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class SettingsCompactionTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    public SettingsCompactionTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Click(View view, string text) => Find(view).OfType<Button>().Single(button => button.Text.ToString() == text).ProcessKey(new(Key.Enter, new()));
    private static (SettingsDialog Form, View View) Form(AppConfig config)
    {
        var form = new SettingsDialog(config, new(), new(), "isolated-profile.db");
        var view = form.BuildView(); Tui.Top.Add(view); Tui.Top.LayoutSubviews(); return (form, view);
    }

    [Theory]
    [InlineData("0", "6000")]
    [InlineData("-1", "6000")]
    [InlineData("2147483648", "6000")]
    [InlineData("1.5", "6000")]
    [InlineData("", "6000")]
    [InlineData("3", "0")]
    [InlineData("3", "-1")]
    [InlineData("3", "536870912")]
    [InlineData("3", "invalid")]
    public void Invalid_compaction_edits_keep_all_general_values_as_drafts(string recent, string summary)
    {
        var config = CliConfigurationEditTests.Configuration(); var before = CliConfigurationEdit.Clone(config);
        var (form, view) = Form(config);
        Field<TextField>(form, "_recentMessagesField").Text = recent;
        Field<TextField>(form, "_summaryCharactersField").Text = summary;
        Field<TextField>(form, "_maxTokensField").Text = "999";
        Click(view, "Save"); Assert.Null(form.Result);
        CliConfigurationEditTests.Equivalent(before, config);
        Assert.Equal(before.Llm.MaxTokens, Field<AppConfig>(form, "_workingAppConfig").Llm.MaxTokens);
        var error = Field<Label>(form, "_mainStatusLabel").Text.ToString()!;
        Assert.True(error.Contains("positive") || error.Contains("536870911"));
        Field<TextField>(form, "_recentMessagesField").Text = "3";
        Field<TextField>(form, "_summaryCharactersField").Text = "3600";
        Click(view, "Save"); Assert.NotNull(form.Result); Assert.Equal(999, form.Result.Config!.Llm.MaxTokens);
    }

    [Fact]
    public void Closing_compaction_edits_preserves_the_opening_values()
    {
        var config = CliConfigurationEditTests.Configuration(); var before = CliConfigurationEdit.Clone(config);
        var (form, view) = Form(config); Field<TextField>(form, "_recentMessagesField").Text = "3";
        Field<TextField>(form, "_summaryCharactersField").Text = "3600";
        Click(view, "Close"); Assert.Null(form.Result); CliConfigurationEditTests.Equivalent(before, config);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Unrelated_saves_preserve_legacy_fallback_counts_and_positive_edits_can_replace_them(int legacy)
    {
        var config = CliConfigurationEditTests.Configuration();
        config.Llm.RecentMessagesToKeep = config.Llm.SummaryMaxCharacters = legacy;
        var (form, view) = Form(config); Field<TextField>(form, "_maxTokensField").Text = "2048";
        Click(view, "Save"); Assert.Equal(legacy, form.Result!.Config!.Llm.RecentMessagesToKeep);
        Assert.Equal(legacy, form.Result.Config.Llm.SummaryMaxCharacters);
        Assert.Equal(2048, form.Result.Config.Llm.MaxTokens);
        Field<TextField>(form, "_recentMessagesField").Text = "3";
        Field<TextField>(form, "_summaryCharactersField").Text = "3600";
        Click(view, "Save"); Assert.Equal(3, form.Result!.Config!.Llm.RecentMessagesToKeep);
        Assert.Equal(3600, form.Result.Config.Llm.SummaryMaxCharacters);
        Assert.Equal(legacy, config.Llm.RecentMessagesToKeep);
    }

    [Fact]
    public void Compaction_explanation_and_footer_fit_a_fifty_column_settings_page()
    {
        Tui.Top.Width = 50; Tui.Top.Height = 20;
        var (form, view) = Form(CliConfigurationEditTests.Configuration());
        var explanation = Find(view).OfType<Label>().Single(label => label.Text.ToString()!.StartsWith("Compaction adapts"));
        var footer = Field<Label>(form, "_mainStatusLabel");
        foreach (var label in new[] { explanation, footer })
            foreach (var line in label.Text.ToString()!.Split('\n')) Assert.True(line.Length <= label.Frame.Width);
        var summary = Field<TextField>(form, "_summaryCharactersField"); summary.SetFocus();
        Assert.True(summary.Frame.Width > 0);
        var save = Find(view).OfType<Button>().Single(button => button.Text.ToString() == "Save");
        Assert.True(save.SuperView.Frame.Bottom <= view.Bounds.Height);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saved_compaction_edits_reach_resumed_runtime_compaction_and_persisted_conversation(bool shorthand)
    {
        var live = CliConfigurationEditTests.Configuration(); var service = new ConfigProbe(live);
        await using var app = new CliApplication(live);
        app.ApplyConversationModelAndEffort(new ConversationState
        {
            SelectedProviderKey = "Cloud.Model", SelectedModelId = "resumed-custom-model",
            CompressionSettings = new() { RecentMessagesToKeep = 11, SummaryMaxCharacters = 9000 }
        }, null);
        var llm = live.Llm; var (form, view) = Form(live);
        Field<TextField>(form, "_recentMessagesField").Text = "3";
        Field<TextField>(form, "_summaryCharactersField").Text = "3600";
        Click(view, "Save"); var result = form.Result!;
        CliConfigurationEdit.Save(service, live, result.OriginalConfig!, result.Config!);
        Assert.Same(llm, live.Llm); Assert.Equal("resumed-custom-model", live.Llm.Model);
        Assert.Equal(3, service.Stored.Llm.RecentMessagesToKeep); Assert.Equal(3600, service.Stored.Llm.SummaryMaxCharacters);
        var limits = (ConversationCompressionSettings)typeof(CliApplication).GetProperty("ActiveCompressionSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        Assert.Equal(32768, limits.ContextLimitTokens); // The selected provider cap still wins.
        var original = Enumerable.Range(0, 12).Select(i => new Message { Id = $"message-{i}", Role = i % 2 == 0 ? "user" : "assistant", Content = $"Message {i}: " + new string('x', 200) }).ToList();
        var context = new ToolContext { Messages = original.ToList() }; var calls = 0;
        var compacted = await CliContextCompactor.CompactAsync(context, limits, shorthand, true,
            (_, applied, _, _, _) =>
            {
                calls++; Assert.Equal(3, applied.RecentMessagesToKeep); Assert.Equal(3600, applied.SummaryMaxCharacters);
                return Task.FromResult<string?>("Retained history from the settings fixture.");
            }, default);
        Assert.True(compacted.Applied); Assert.Equal(1, calls);
        Assert.True(context.Messages.Count < original.Count);
        foreach (var pair in context.Messages.TakeLast(3).Zip(original.TakeLast(3))) Assert.Same(pair.First, pair.Second);
        var saved = (ConversationState)typeof(CliApplication).GetMethod("CreateConversationState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(app, [context])!;
        Assert.Equal(3, saved.CompressionSettings!.RecentMessagesToKeep); Assert.Equal(3600, saved.CompressionSettings.SummaryMaxCharacters);
        Assert.Equal("resumed-custom-model", saved.SelectedModelId);
    }

    [Fact]
    public void Concurrent_compaction_edits_conflict_without_changing_live_settings_or_stored_values()
    {
        var live = CliConfigurationEditTests.Configuration(); var service = new ConfigProbe(live);
        var (form, view) = Form(live); Field<TextField>(form, "_recentMessagesField").Text = "3"; Click(view, "Save");
        service.Stored.Llm.RecentMessagesToKeep = 7;
        Assert.Throws<InvalidOperationException>(() => CliConfigurationEdit.Save(service, live, form.Result!.OriginalConfig!, form.Result.Config!));
        Assert.Equal(12, live.Llm.RecentMessagesToKeep); Assert.Equal(7, service.Stored.Llm.RecentMessagesToKeep);
    }

    private sealed class ConfigProbe(AppConfig config) : IConfigService
    {
        internal AppConfig Stored = CliConfigurationEdit.Clone(config);
        public AppConfig LoadConfig(string? directory = null) => CliConfigurationEdit.Clone(Stored);
        public AppConfig LoadOrCreateConfig(string? directory = null) => LoadConfig(directory);
        public void SaveConfig(AppConfig updated, string? directory = null) => Stored = CliConfigurationEdit.Clone(updated);
        public string GetConfigPath() => "isolated-profile.db";
        public string GetCachedConfigPath() => GetConfigPath();
    }
}
