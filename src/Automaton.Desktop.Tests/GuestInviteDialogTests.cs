using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.UI.Surfaces;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The "Invite a guest" dialog rendered in the real MainWindow. A binding error in an overlay
/// only shows when it is drawn, which the build does not do.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class GuestInviteDialogTests
{
    [Fact]
    public Task TheDialogRendersMakesALinkListsInvitesAndEndsOne() => Run(() =>
    {
        var invites = new List<WebUiGuestInviteRow>
        {
            new("inv-1", "Bob", "Joined", "Joined 5 Nov 12:00 from 203.0.113.5."),
            new("inv-0", "Carol", "Ended", "Ended 4 Nov 09:00."),
        };
        var ended = new List<string>();
        var closed = false;
        var dialog = new GuestInviteDialogViewModel(
            "Holiday plans",
            (name, history) => Task.FromResult(new WebUiGuestInviteResult(true, "https://relay.example.com/guest/i/" + new string('a', 43), null, "A warning")),
            () => invites,
            id => { ended.Add(id); return true; },
            () => closed = true);

        var viewModel = new MainWindowViewModel { GuestInviteDialog = dialog, ShowGuestInviteDialog = true };
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = viewModel };
        window.Show();
        Pump();

        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text ?? string.Empty).ToList();
        Assert.Contains("Invite a guest", texts);
        Assert.Contains(texts, text => text.Contains("Holiday plans", StringComparison.Ordinal));
        Assert.Contains("Joined 5 Nov 12:00 from 203.0.113.5.", texts);

        // Only a standing invite can be ended.
        var endButtons = window.GetVisualDescendants().OfType<Button>().Where(button => Equals(button.Content, "End") && button.IsVisible).ToList();
        Assert.Single(endButtons);

        dialog.GuestName = "Alice";
        Assert.True(dialog.CanCreate);
        dialog.CreateCommand.Execute(null);
        Pump();
        Assert.True(dialog.HasLink);
        Assert.True(dialog.HasWarning);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), box => (box.Text ?? string.Empty).StartsWith("https://relay.example.com/guest/i/", StringComparison.Ordinal));

        // Making the link re-read the list, so the rows (and their buttons) are new ones.
        var end = window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "End") && button.IsVisible);
        end.Command!.Execute(end.CommandParameter);
        Pump();
        Assert.Equal(["inv-1"], ended);

        dialog.CloseCommand.Execute(null);
        Assert.True(closed);
        Assert.False(dialog.HasLink);
        window.Close();
    });

    [Fact]
    public Task AChatThatCannotHaveGuestsSaysWhyAndOffersNoForm() => Run(() =>
    {
        var dialog = new GuestInviteDialogViewModel(
            "Remote chat",
            (_, _) => throw new InvalidOperationException("must not be called"),
            () => Array.Empty<WebUiGuestInviteRow>(),
            _ => false,
            () => { },
            "Guests can only be invited into chats on this machine.");

        var viewModel = new MainWindowViewModel { GuestInviteDialog = dialog, ShowGuestInviteDialog = true };
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = viewModel };
        window.Show();
        Pump();

        Assert.False(dialog.CanCreate);
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).Select(block => block.Text ?? string.Empty).ToList();
        Assert.Contains("Guests can only be invited into chats on this machine.", texts);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Create link") && button.IsEffectivelyVisible);
        window.Close();
    });

    private static void Pump()
    {
        for (var i = 0; i < 8; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(NativeChatTestApp));
        await session.Dispatch(test, CancellationToken.None);
    }
}
