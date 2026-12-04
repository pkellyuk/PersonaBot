using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The person's own Linux account (PersonAccounts): their name, user name and password, asked for in the setup
/// wizard, once at the next start on installs made before it, and in Settings. It is made in every Debian and
/// Ubuntu machine after it starts, with sudo that never asks for the password; machines installed after it run
/// their desktop as this account.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly TextBox _personName = new() { PlaceholderText = Loc.Text("Your name") };
    private readonly TextBox _personUser = new() { PlaceholderText = Loc.Text("Linux user name, e.g. alex") };
    private readonly TextBox _personPassword = new() { PasswordChar = '●', PlaceholderText = Loc.Format("At least {0} characters", PersonAccounts.MinimumPasswordLength) };
    private readonly TextBox _personPasswordAgain = new() { PasswordChar = '●', PlaceholderText = Loc.Text("The same password again") };
    private bool _personUserEdited;
    private bool _personFormWired;
    private IGuestRuntime? _personAccountRuntime;

    /// <summary>Asked once per run of the app, however many machine tabs are open.</summary>
    private static bool _personPromptShown;

    /// <summary>The Linux users the bots already have, which the person's may not take.</summary>
    private IEnumerable<string?> PersonaUsers => (_personas ?? new PersonaStore()).All.Select(p => p.LinuxUser);

    /// <summary>The name, user name and password fields, filled from the saved account when there is one.</summary>
    private Control BuildPersonAccountForm(bool changing)
    {
        Trace.WriteLine($"PersonaBotView.BuildPersonAccountForm enter: changing={changing}");
        var current = PersonAccounts.Load();
        Trace.WriteLine($"PersonaBotView.BuildPersonAccountForm: saved account={current != null}, wired={_personFormWired}");
        if (!_personFormWired)
        {
            _personFormWired = true;
            // The user name follows the name until the person edits it themselves.
            _personName.TextChanged += (_, _) =>
            {
                if (_personUserEdited) return;
                var name = _personName.Text ?? "";
                _personUser.Text = name.Trim().Length == 0 ? "" : PersonAccounts.SuggestUser(name, PersonaUsers);
            };
            _personUser.TextChanged += (_, _) =>
            {
                if (_personUser.IsFocused) _personUserEdited = true;
            };
        }
        if (current != null)
        {
            _personUserEdited = true;
            _personName.Text = current.Name;
            _personUser.Text = current.LinuxUser;
        }
        _personPassword.Text = ""; _personPasswordAgain.Text = "";
        if (current != null) _personPassword.PlaceholderText = Loc.Text("Leave blank to keep your password");
        // The wizard and account dialog reuse these fields, including when returning to a previous page.
        if (_personName.Parent is StackPanel previousForm) previousForm.Children.Clear();
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(Label(Loc.Text("Your name"))); form.Children.Add(_personName);
        form.Children.Add(Label(Loc.Text("Your Linux user name"))); form.Children.Add(_personUser);
        form.Children.Add(Label(current == null ? Loc.Text("Choose a password") : Loc.Text("New password"))); form.Children.Add(_personPassword);
        form.Children.Add(Label(Loc.Text("Password again"))); form.Children.Add(_personPasswordAgain);
        form.Children.Add(new TextBlock
        {
            Text = Loc.Format("Your own account on every Linux computer, with sudo: `sudo bash` never asks for your password. The password is for logging in (and unlocking the " +
                "screen). PersonaBot keeps only Linux's one-way hash of it, never the password itself.{0}", (changing && current != null ? Loc.Text(" Computers installed before you made this account keep their own desktop user; your account is added beside it.") : "")),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#A9B5CC")
        });
        Trace.WriteLine("PersonaBotView.BuildPersonAccountForm exit");
        return form;
    }

    /// <summary>Checks the form and saves the account; throws <see cref="ArgumentException"/> with a message for the person.</summary>
    private PersonAccount SavePersonAccountFromForm()
    {
        Trace.WriteLine("PersonaBotView.SavePersonAccountFromForm enter");
        var password = _personPassword.Text ?? "";
        var again = _personPasswordAgain.Text ?? "";
        var keep = password.Length == 0 && again.Length == 0 && PersonAccounts.Load() != null;
        Trace.WriteLine($"PersonaBotView.SavePersonAccountFromForm: keep existing password={keep}");
        if (!keep && password != again)
        {
            Trace.TraceWarning("PersonaBotView.SavePersonAccountFromForm: the two passwords differ, not saving");
            throw new ArgumentException(Loc.Text("The two passwords are different."));
        }
        var account = PersonAccounts.Save(_personName.Text ?? "", _personUser.Text ?? "", keep ? null : password, PersonaUsers);
        _personPassword.Text = ""; _personPasswordAgain.Text = "";
        Trace.WriteLine($"PersonaBotView.SavePersonAccountFromForm exit: {account.LinuxUser}");
        return account;
    }

    /// <summary>The account dialog, from Settings or once at start-up; saving applies it to the running computer.</summary>
    private void ShowPersonAccountDialog(bool firstTime)
    {
        Trace.WriteLine($"PersonaBotView.ShowPersonAccountDialog enter: firstTime={firstTime}");
        var error = new TextBlock { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Spacing = 12 };
        if (firstTime)
        {
            form.Children.Add(new TextBlock { Text = Loc.Text("PersonaBot now gives you your own account on its Linux computers. Choose your user name and a password."), TextWrapping = TextWrapping.Wrap });
        }
        form.Children.Add(BuildPersonAccountForm(changing: true));
        form.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttons.Children.Add(Button(Loc.Text("Save account"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.ShowPersonAccountDialog: Save account clicked (firstTime={firstTime})");
            try
            {
                SavePersonAccountFromForm();
                CloseModal();
                SetStatus(Loc.Text("Your Linux account is saved."));
                await ApplyPersonAccountAsync(_lifetime.Token);
            }
            catch (ArgumentException ex)
            {
                Trace.TraceWarning($"PersonaBotView.ShowPersonAccountDialog: account not saved: {ex.Message}");
                error.Text = ex.Message;
            }
        }, ButtonKind.Primary));
        buttons.Children.Add(Button(firstTime ? Loc.Text("Later") : Loc.Text("Cancel"), () =>
        {
            Trace.WriteLine($"PersonaBotView.ShowPersonAccountDialog: {(firstTime ? "Later" : "Cancel")} clicked");
            if (firstTime) PersonAccounts.MarkAsked();
            CloseModal();
        }));
        form.Children.Add(buttons);
        ShowModal(Loc.Text("Your Linux account"), form);
        _personName.Focus();
        Trace.WriteLine("PersonaBotView.ShowPersonAccountDialog exit: dialog shown");
    }

    /// <summary>On an install made before accounts, asks once (per install) for the person's account.</summary>
    private void AskForPersonAccountOnce()
    {
        if (_preview || _personPromptShown || PersonAccounts.Asked)
        {
            Trace.WriteLine($"PersonaBotView.AskForPersonAccountOnce: not asking (preview={_preview}, shownThisRun={_personPromptShown}, askedBefore={PersonAccounts.Asked})");
            return;
        }
        Trace.WriteLine("PersonaBotView.AskForPersonAccountOnce enter: asking for the person's account");
        _personPromptShown = true;
        ShowPersonAccountDialog(firstTime: true);
        Trace.WriteLine("PersonaBotView.AskForPersonAccountOnce exit");
    }

    /// <summary>
    /// Makes or updates the person's account on the running Debian or Ubuntu computer: password, sudo without a
    /// password, desktop groups. Never fatal: a failure is said on the status line and tried again next start.
    /// </summary>
    private async Task ApplyPersonAccountAsync(CancellationToken token)
    {
        var runtime = _vm;
        if (runtime == null || !ReferenceEquals(runtime, _personAccountRuntime) || _closing)
            return;
        var account = PersonAccounts.Load();
        if (account == null || CurrentProfile.AccountStyle != GuestAccountStyle.Debian)
        {
            Trace.WriteLine($"PersonaBotView.ApplyPersonAccountAsync: nothing to do (account={account != null}, vm={_vm != null}, style={CurrentProfile.AccountStyle})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ApplyPersonAccountAsync enter: {account.LinuxUser}");
        try
        {
            var output = await runtime.Shell.ExecuteAsync(PersonAccounts.GuestScript(account), token);
            Trace.WriteLine($"PersonaBotView.ApplyPersonAccountAsync exit: {output.Trim()}");
            var ready = output.Contains($"PERSONABOT_PERSON_ACCOUNT {account.LinuxUser} ready", StringComparison.Ordinal);
            Trace.WriteLine($"PersonaBotView.ApplyPersonAccountAsync: {account.LinuxUser} ready={ready}");
            if (!ready)
                SetStatus(Loc.Format("Your Linux account {0} couldn't be set up on this computer: {1}", account.LinuxUser, output.Trim()));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            Trace.WriteLine($"PersonaBotView.ApplyPersonAccountAsync failed: {ex}");
            SetStatus(Loc.Format("Your Linux account {0} couldn't be set up on this computer: {1}", account.LinuxUser, ex.Message));
        }
    }
}
