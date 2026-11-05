using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using TuiApplication = Terminal.Gui.Application;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class SettingsPreservationTests : IDisposable
{
    public SettingsPreservationTests() => TuiApplication.Init(new FakeDriver());

    public void Dispose() => TuiApplication.Shutdown();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void No_op_save_preserves_complete_configuration_and_current_model(bool providerForm)
    {
        var live = CliConfigurationEditTests.Configuration();
        var before = CliConfigurationEdit.Clone(live);
        var (form, view) = Form(live, providerForm);

        Click(view, "Save");

        CliConfigurationEditTests.Equivalent(before, Result(form));
        CliConfigurationEditTests.Equivalent(before, live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Provider_rename_retains_hidden_metadata_and_updates_selection(bool providerForm)
    {
        var live = CliConfigurationEditTests.Configuration();
        var provider = CliConfigurationEdit.Clone(live.Providers["Cloud.Model"]);
        var (form, view) = Form(live, providerForm);
        Field<TextField>(form, providerForm ? "_nameField" : "_providerNameField").Text = "renamed";

        Click(view, "Save");

        var saved = Result(form);
        CliConfigurationEditTests.Equivalent(provider, saved.Providers["renamed"]);
        Assert.DoesNotContain("Cloud.Model", saved.Providers.Keys);
        Assert.Equal("renamed", saved.DefaultProvider);
        Assert.Equal("renamed", saved.Llm.Provider);
        Assert.Equal("custom-model", saved.Llm.Model);
        Assert.Contains("Cloud.Model", live.Providers.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Close_discards_edits_without_modifying_live_settings(bool providerForm)
    {
        var live = CliConfigurationEditTests.Configuration();
        var before = CliConfigurationEdit.Clone(live);
        var (form, view) = Form(live, providerForm);
        Field<TextField>(form, providerForm ? "_modelField" : "_providerModelField").Text = "edited";

        Click(view, "Close");

        Assert.Null(form is SettingsDialog settings ? settings.Result : ((ProviderSettingsDialog)form).Result as object);
        CliConfigurationEditTests.Equivalent(before, live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clearing_a_credential_is_an_edit_and_does_not_restore_the_old_secret(bool providerForm)
    {
        var (form, view) = Form(CliConfigurationEditTests.Configuration(), providerForm);
        Field<TextField>(form, providerForm ? "_apiKeyField" : "_providerApiKeyField").Text = string.Empty;
        // Disabled providers may intentionally have no credentials.
        Field<CheckBox>(form, providerForm ? "_enabledCheckBox" : "_providerEnabledCheckBox").Checked = false;

        Click(view, "Save");

        Assert.True(string.IsNullOrEmpty(Result(form).Providers["Cloud.Model"].ApiKey));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_apply_keeps_the_form_open_and_displays_the_error(bool providerForm)
    {
        var live = CliConfigurationEditTests.Configuration();
        var closed = false;
        View view;
        if (providerForm)
        {
            var page = new ProviderPage();
            page.Configure(() => (live, "test.db", false), _ => throw new InvalidOperationException("Reopen the form"));
            page.CloseRequested += () => closed = true;
            page.OnNavigatedTo();
            view = page.Root;
        }
        else
        {
            var page = new SettingsPage();
            page.Configure(() => (live, new ConnectionConfig(), new SyslogConfig(), "test.db", null),
                _ => throw new InvalidOperationException("Reopen the form"));
            page.CloseRequested += () => closed = true;
            page.OnNavigatedTo();
            view = page.Root;
        }

        Click(view, "Save");

        Assert.False(closed);
        Assert.Contains(Descendants(view).OfType<Label>(), label => label.Text.ToString() == "Reopen the form");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Duplicate_provider_names_are_rejected_without_overwriting_a_provider(bool providerForm)
    {
        var live = CliConfigurationEditTests.Configuration();
        live.Providers["other"] = CliConfigurationEdit.Clone(live.Providers["Cloud.Model"]);
        var before = CliConfigurationEdit.Clone(live);
        var (form, view) = Form(live, providerForm);
        Field<TextField>(form, providerForm ? "_nameField" : "_providerNameField").Text = "other";

        Click(view, "Save");

        Assert.Null(form is SettingsDialog settings ? settings.Result : ((ProviderSettingsDialog)form).Result as object);
        CliConfigurationEditTests.Equivalent(before, live);
    }

    [Fact]
    public void Settings_save_preserves_unexposed_connection_settings()
    {
        var connection = new ConnectionConfig { Master = new MasterConnectionSettings { WebUiEnabled = true } };
        var form = new SettingsDialog(CliConfigurationEditTests.Configuration(), connection, new SyslogConfig(), "test.db");

        Click(form.BuildView(), "Save");

        Assert.True(form.Result!.ConnectionConfig!.Master.WebUiEnabled);
        Assert.True(connection.Master.WebUiEnabled);
    }

    private static (object Form, View View) Form(AppConfig config, bool providerForm)
    {
        if (providerForm)
        {
            var form = new ProviderSettingsDialog(config, "test.db", false);
            return (form, form.BuildView());
        }

        var settings = new SettingsDialog(config, new ConnectionConfig(), new SyslogConfig(), "test.db");
        return (settings, settings.BuildView());
    }

    private static AppConfig Result(object form) => form is SettingsDialog settings
        ? Assert.IsType<AppConfig>(settings.Result?.Config)
        : Assert.IsType<AppConfig>(((ProviderSettingsDialog)form).Result?.UpdatedConfig);

    private static T Field<T>(object form, string name)
    {
        if (form is ProviderSettingsDialog provider)
        {
            form = provider.Editor;
            name = name switch { "_nameField" => "_providerNameField", "_modelField" => "_providerModelField",
                "_apiKeyField" => "_providerApiKeyField", "_enabledCheckBox" => "_providerEnabledCheckBox", _ => name };
        }
        return (T)form.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
    }

    private static IEnumerable<View> Descendants(View view)
        => view.Subviews.SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private static void Click(View view, string text)
    {
        var button = Descendants(view).OfType<Button>().Single(item => item.Text.ToString() == text);
        var handler = (Action?)typeof(Button).GetField("Clicked", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(button);
        handler!.Invoke();
    }
}
