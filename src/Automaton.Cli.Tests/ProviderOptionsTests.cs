using System.Reflection;
using System.Text.Json;
using System.Net;
using System.Text;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ProviderOptionsTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    public ProviderOptionsTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }
    private static T Field<T>(object form, string name) => (T)form.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Click(View view, string title)
    {
        var button = Find(view).OfType<Button>().Single(item => item.Text.ToString() == title);
        button.SetFocus(); button.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
    }
    private static (object Form, SettingsDialog Editor, View View, AppConfig Original) Form(bool standalone)
    {
        var config = CliConfigurationEditTests.Configuration();
        config.Providers["Other"] = new ProviderConfig { Type = "openai-compatible", BaseUrl = "https://other.invalid/v1", DefaultModel = "other-model" };
        config.Providers.First().Value.SuggestReplies = true;
        object form = standalone ? new ProviderSettingsDialog(config, "test.db", false) : new SettingsDialog(config, new(), new(), "test.db");
        var editor = form is ProviderSettingsDialog provider ? provider.Editor : (SettingsDialog)form;
        var view = form is ProviderSettingsDialog wrapper ? wrapper.BuildView() : editor.BuildView();
        Tui.Top.Add(view); Tui.Top.LayoutSubviews();
        return (form, editor, view, config);
    }
    private static AppConfig Saved(object form) => form is ProviderSettingsDialog provider ? provider.Result!.Value.UpdatedConfig! : ((SettingsDialog)form).Result!.Config!;
    private static bool HasResult(object form) => form is ProviderSettingsDialog provider ? provider.Result != null : ((SettingsDialog)form).Result != null;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Cloud_option_uses_Enter_and_saves_only_the_selected_provider_without_mutating_live_settings(bool standalone, bool cloud)
    {
        var (form, editor, view, original) = Form(standalone); var before = CliConfigurationEdit.Clone(original);
        var tabs = Find(view).OfType<TabView>().Single(); tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Model options");
        Tui.Top.LayoutSubviews(); var check = Field<CheckBox>(editor, "_providerIsCloud");
        Assert.True(check.Checked); check.SetFocus();
        if (check.Checked != cloud) check.ProcessKey(new(Key.Enter, new()));
        Assert.Equal(cloud, check.Checked); Assert.False(HasResult(form));
        CliConfigurationEditTests.Equivalent(before, original);
        Click(view, "Save"); var saved = Saved(form);
        Assert.Equal(cloud, saved.Providers[original.Providers.Keys.First()].IsCloud);
        Assert.False(saved.Providers["Other"].IsCloud); Assert.True(saved.Providers.First().Value.SuggestReplies);
        CliConfigurationEditTests.Equivalent(before, original);
    }

    [Fact]
    public void Cloud_drafts_follow_provider_switch_rename_and_reset_without_cross_provider_leaks()
    {
        var (form, editor, view, original) = Form(true); var list = Field<ListView>(editor, "_providerListView");
        var check = Field<CheckBox>(editor, "_providerIsCloud"); check.Checked = false;
        list.SelectedItem = 1; Assert.False(check.Checked); check.Checked = true;
        list.SelectedItem = 0; Assert.False(check.Checked);
        Click(view, "Reset"); Assert.True(check.Checked);
        list.SelectedItem = 1; Assert.True(check.Checked); Field<TextField>(editor, "_providerNameField").Text = "Renamed provider";
        Click(view, "Save"); var saved = Saved(form);
        Assert.True(saved.Providers[original.Providers.Keys.First()].IsCloud); Assert.True(saved.Providers["Renamed provider"].IsCloud);
        Assert.False(original.Providers["Other"].IsCloud); Assert.DoesNotContain("Other", saved.Providers.Keys);
    }

    [Fact]
    public void Cloud_edit_is_discarded_on_Close_and_merges_with_unrelated_provider_edits()
    {
        var (form, editor, view, original) = Form(false); var before = CliConfigurationEdit.Clone(original);
        Field<CheckBox>(editor, "_providerIsCloud").Checked = false; Click(view, "Close");
        Assert.False(HasResult(form)); CliConfigurationEditTests.Equivalent(before, original); Tui.Top.RemoveAll();
        var next = new ProviderSettingsDialog(original, "test.db", false); var nextView = next.BuildView(); Tui.Top.Add(nextView);
        Field<CheckBox>(next.Editor, "_providerIsCloud").Checked = false; Click(nextView, "Save");
        var current = CliConfigurationEdit.Clone(original); current.Providers.First().Value.BaseUrl = "https://changed.invalid";
        var merged = CliConfigurationEdit.Merge(original, Saved(next), current);
        Assert.False(merged.Providers.First().Value.IsCloud); Assert.Equal("https://changed.invalid", merged.Providers.First().Value.BaseUrl);
        CliConfigurationEditTests.Equivalent(before, original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_entrypoints_save_output_reasoning_and_typed_parameters_while_preserving_other_preferences(bool standalone)
    {
        var (form, editor, view, original) = Form(standalone);
        var before = CliConfigurationEdit.Clone(original); var key = original.Providers.Keys.First();
        Field<TextField>(editor, "_providerOutputField").Text = "2048";
        Field<TextField>(editor, "_providerEffortsField").Text = "none, low, high, max";
        Field<TextView>(editor, "_providerParametersField").Text = "{\"top_p\":0.15,\"stream_options\":{\"include_usage\":true},\"stops\":[\"END\"]}";
        Click(view, "Save");
        var saved = Saved(form).Providers[key];
        Assert.Equal(2048, saved.MaxOutputTokens); Assert.Equal(new[] { "none", "low", "high", "max" }, saved.ReasoningEffortLevels);
        Assert.True(saved.IsCloud); Assert.True(saved.SuggestReplies);
        Assert.Equal(0.15, saved.RequestParameters["top_p"].GetDouble());
        Assert.True(saved.RequestParameters["stream_options"].GetProperty("include_usage").GetBoolean());
        Assert.Equal("END", saved.RequestParameters["stops"][0].GetString());
        CliConfigurationEditTests.Equivalent(before, original);
    }

    [Fact]
    public async Task Saved_request_parameters_reach_the_real_provider_request_without_overriding_its_token_limit()
    {
        var (form, editor, view, original) = Form(true);
        Field<TextView>(editor, "_providerParametersField").Text = "{\"top_p\":0.21,\"chat_template_kwargs\":{\"enable_thinking\":false},\"cache_prompt\":true}";
        Click(view, "Save"); var config = Saved(form).Providers[original.Providers.Keys.First()];
        using var handler = new CaptureHandler(); using var http = new HttpClient(handler);
        var provider = new ProviderFactory(NullLoggerFactory.Instance, http).CreateProvider("fixture", config);
        var response = await provider.GenerateResponseAsync([new Message { Role = "user", Content = "fixture input" }], [], "fixture-model", maxTokens: 100);
        Assert.Equal("configured", response.Text);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(0.21, body.RootElement.GetProperty("top_p").GetDouble());
        Assert.False(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.True(body.RootElement.GetProperty("cache_prompt").GetBoolean());
        Assert.Equal(100, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("fixture-model", body.RootElement.GetProperty("model").GetString());
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"configured\"}}]}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public void Changing_providers_preserves_each_draft_and_default_selection_does_not_replace_the_current_chat_model()
    {
        var (form, editor, view, original) = Form(true); var keys = original.Providers.Keys.ToArray();
        var list = Field<ListView>(editor, "_providerListView");
        Field<TextField>(editor, "_providerOutputField").Text = "123";
        Field<TextView>(editor, "_providerParametersField").Text = "{\"first\":true}";
        list.SelectedItem = 1;
        Field<TextField>(editor, "_providerOutputField").Text = "432";
        Field<TextView>(editor, "_providerParametersField").Text = "{\"second\":2}";
        Field<CheckBox>(editor, "_providerDefaultCheckBox").Checked = true;
        list.SelectedItem = 0;
        Assert.Equal("123", Field<TextField>(editor, "_providerOutputField").Text.ToString());
        Assert.Contains("first", Field<TextView>(editor, "_providerParametersField").Text.ToString());
        Click(view, "Save"); var saved = Saved(form);
        Assert.Equal(123, saved.Providers[keys[0]].MaxOutputTokens); Assert.Equal(432, saved.Providers[keys[1]].MaxOutputTokens);
        Assert.Equal(keys[1], saved.DefaultProvider); Assert.Equal(original.Llm.Provider, saved.Llm.Provider); Assert.Equal(original.Llm.Model, saved.Llm.Model);
        Assert.Equal(2, saved.Providers[keys[1]].RequestParameters["second"].GetInt32());
    }

    [Theory]
    [InlineData("output", "0")]
    [InlineData("output", "2147483648")]
    [InlineData("context", "invalid")]
    [InlineData("levels", "low, LOW")]
    [InlineData("parameters", "[]")]
    [InlineData("parameters", "{broken JSON")]
    [InlineData("parameters", "{\"same\":1,\"same\":2}")]
    [InlineData("parameters", "{\"max_tokens\":999999}")]
    public void Invalid_values_block_save_and_provider_switch_without_discarding_the_draft(string field, string value)
    {
        var (form, editor, view, original) = Form(false); var before = CliConfigurationEdit.Clone(original);
        var name = field switch { "output" => "_providerOutputField", "context" => "_providerMaxContextField", "levels" => "_providerEffortsField", _ => "_providerParametersField" };
        if (field == "parameters") Field<TextView>(editor, name).Text = value; else Field<TextField>(editor, name).Text = value;
        var list = Field<ListView>(editor, "_providerListView"); list.SelectedItem = 1;
        Assert.Equal(0, list.SelectedItem);
        Assert.Equal(value, field == "parameters" ? Field<TextView>(editor, name).Text.ToString() : Field<TextField>(editor, name).Text.ToString());
        Click(view, "Save"); Assert.False(HasResult(form)); CliConfigurationEditTests.Equivalent(before, original);
    }

    [Fact]
    public void Request_parameter_size_and_depth_limits_fail_explicitly_and_Reset_restores_the_complete_selected_provider()
    {
        var (form, editor, view, original) = Form(true);
        var field = Field<TextView>(editor, "_providerParametersField");
        field.Text = "{\"large\":\"" + new string('x', 65536) + "\"}";
        Click(view, "Save"); Assert.False(HasResult(form));
        Assert.Contains("65,536", Field<Label>(editor, "_mainStatusLabel").Text.ToString());
        field.Text = new string('[', 33) + "0" + new string(']', 33);
        Click(view, "Save"); Assert.False(HasResult(form));
        Assert.Contains("depth", Field<Label>(editor, "_mainStatusLabel").Text.ToString());
        Click(view, "Reset"); Click(view, "Save");
        CliConfigurationEditTests.Equivalent(original, Saved(form));
    }

    [Fact]
    public void Blank_caps_and_reasoning_restore_inheritance_and_Close_discards_every_advanced_edit()
    {
        var (form, editor, view, original) = Form(false); var before = CliConfigurationEdit.Clone(original);
        Field<TextField>(editor, "_providerOutputField").Text = "100";
        Field<TextView>(editor, "_providerParametersField").Text = "{}";
        Click(view, "Close"); Assert.False(HasResult(form)); CliConfigurationEditTests.Equivalent(before, original);
        Tui.Top.RemoveAll();
        var config = CliConfigurationEdit.Clone(original); config.Providers.First().Value.MaxOutputTokens = 500;
        var next = new SettingsDialog(config, new(), new(), "test.db"); var nextView = next.BuildView(); Tui.Top.Add(nextView);
        Field<TextField>(next, "_providerOutputField").Text = ""; Field<TextField>(next, "_providerEffortsField").Text = "";
        Field<TextField>(next, "_providerMaxContextField").Text = "";
        Click(nextView, "Save"); var saved = next.Result!.Config!.Providers.First().Value;
        Assert.Null(saved.MaxOutputTokens); Assert.Null(saved.MaxContextTokens); Assert.Null(saved.ReasoningEffortLevels);
    }

    [Theory]
    [InlineData(false, 50, 20)]
    [InlineData(false, 80, 24)]
    [InlineData(true, 50, 20)]
    [InlineData(true, 80, 24)]
    public void Both_provider_entrypoints_are_compact_and_scrolling_reveals_advanced_fields(bool standalone, int width, int height)
    {
        Tui.Top.Width = width; Tui.Top.Height = height;
        var (_, editor, view, _) = Form(standalone);
        var tabs = Find(view).OfType<TabView>().Single();
        if (standalone) Assert.Equal(new[] { "Providers", "Model options" }, tabs.Tabs.Select(tab => tab.Text.ToString()));
        tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Model options");
        for (var i = 0; i < 3; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); }
        var cloud = Field<CheckBox>(editor, "_providerIsCloud"); cloud.SetFocus();
        var optionsScroll = Find(tabs.SelectedTab.View).OfType<ScrollView>().Single();
        Assert.InRange(cloud.Frame.Top + optionsScroll.ContentOffset.Y, 0, optionsScroll.Bounds.Height - 1);
        Assert.True(cloud.Frame.Right <= cloud.SuperView!.Bounds.Width);
        var json = Field<TextView>(editor, "_providerParametersField"); json.SetFocus();
        var scroll = Find(tabs.SelectedTab.View).OfType<ScrollView>().Single();
        Assert.True(json.Frame.Top + scroll.ContentOffset.Y >= 0);
        Assert.True(json.Frame.Top + scroll.ContentOffset.Y + Math.Min(json.Frame.Height, scroll.Bounds.Height) <= scroll.Bounds.Height);
        Assert.True(json.Frame.Right <= json.SuperView!.Bounds.Width);
        var save = Find(view).OfType<Button>().Single(button => button.Text.ToString() == "Save");
        Assert.True(save.Frame.Bottom <= save.SuperView!.Bounds.Height);
        var before = json.Text.ToString();
        for (var i = 0; i < 80 && !save.HasFocus; i++) Tui.Top.ProcessKey(new KeyEvent(Key.Tab, new KeyModifiers()));
        Assert.True(save.HasFocus, "Tab must leave the JSON editor and reach Save."); Assert.Equal(before, json.Text.ToString());
    }
}
