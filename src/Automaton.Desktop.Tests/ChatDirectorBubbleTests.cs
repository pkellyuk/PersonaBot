using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>The bubble is saved as a setting, so these must never reach the real config.db.</summary>
internal static class DesktopTestDatabase
{
    [ModuleInitializer]
    internal static void UseOwnDatabase() => ConfigDatabase.ConfigureDatabaseFileName("automaton-desktop-tests.db");
}

/// <summary>The real ChatView, driven with the mouse: move the Director bubble, hide it, bring it back.</summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class ChatDirectorBubbleTests
{
    [Fact]
    public Task DraggingMovesTheBubbleRemembersItAndDoesNotStartTheDirector() => Run(() =>
    {
        var viewModel = NewViewModel();
        var (window, bubble) = Show(viewModel);

        var start = Centre(bubble, window);
        var end = start + new Vector(-200, 150);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        Pump();
        window.MouseMove(end);
        Pump();
        window.MouseUp(end, MouseButton.Left);
        Pump();

        var moved = Assert.IsType<TranslateTransform>(bubble.RenderTransform);
        Assert.InRange(moved.X, -201, -199);
        Assert.InRange(moved.Y, 149, 151);
        Assert.False(viewModel.IsChatDirectorPanelOpen);
        Assert.False(bubble.IsPressed);

        var saved = NewViewModel().LoadChatDirectorBubbleOffset();
        Assert.InRange(saved.X, -201, -199);
        Assert.InRange(saved.Y, 149, 151);
        window.Close();
    });

    [Fact]
    public Task TheBubbleCannotBeDraggedOutOfTheChat() => Run(() =>
    {
        var viewModel = NewViewModel();
        var (window, bubble) = Show(viewModel);

        var start = Centre(bubble, window);
        var end = new Point(-500, -500);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        Pump();
        window.MouseMove(end);
        Pump();
        window.MouseUp(end, MouseButton.Left);
        Pump();

        var topLeft = bubble.TranslatePoint(new Point(0, 0), window)!.Value;
        Assert.InRange(topLeft.X, -1, 1);
        Assert.InRange(topLeft.Y, -1, 1);
        window.Close();
    });

    [Fact]
    public Task HideButtonHidesItWithoutStartingTheDirectorAndChatControlsBringItBack() => Run(() =>
    {
        var viewModel = NewViewModel();
        var (window, bubble) = Show(viewModel);

        var hide = bubble.GetLogicalDescendantsOfName("ChatDirectorBubbleHide");
        var centre = Centre(hide, window);
        window.MouseMove(centre);
        window.MouseDown(centre, MouseButton.Left);
        Pump();
        window.MouseUp(centre, MouseButton.Left);
        Pump();

        Assert.False(viewModel.ShowChatDirectorBubble);
        Assert.False(bubble.IsVisible);
        Assert.False(viewModel.IsChatDirectorPanelOpen);
        Assert.False(NewViewModel().ShowChatDirectorBubble);

        viewModel.ShowChatDirectorBubble = true;
        Pump();
        Assert.True(bubble.IsVisible);
        Assert.True(NewViewModel().ShowChatDirectorBubble);
        window.Close();
    });

    [Fact]
    public Task PlainClickStillOpensTheDirectorAndLeavesTheBubbleUnpressed() => Run(() =>
    {
        var viewModel = NewViewModel();
        var (window, bubble) = Show(viewModel);

        var centre = Centre(bubble, window);
        window.MouseMove(centre);
        window.MouseDown(centre, MouseButton.Left);
        Pump();
        window.MouseUp(centre, MouseButton.Left);
        Pump();

        Assert.True(viewModel.IsChatDirectorPanelOpen);
        Assert.False(bubble.IsPressed);
        window.Close();
    });

    [Fact]
    public Task RightClickDoesNotStartTheDirector() => Run(() =>
    {
        var viewModel = NewViewModel();
        var (window, bubble) = Show(viewModel);

        var centre = Centre(bubble, window);
        window.MouseMove(centre);
        window.MouseDown(centre, MouseButton.Right);
        Pump();
        window.MouseUp(centre, MouseButton.Right);
        Pump();

        Assert.False(viewModel.IsChatDirectorPanelOpen);
        window.Close();
    });

    private static MainWindowViewModel NewViewModel() => new();

    private static (Window Window, Button Bubble) Show(MainWindowViewModel viewModel)
    {
        // Each test starts from the default: shown, in its corner.
        viewModel.ShowChatDirectorBubble = true;
        viewModel.SaveChatDirectorBubbleOffset(0, 0);

        var view = new ChatView { DataContext = viewModel };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        Pump();
        return (window, view.FindControl<Button>("ChatDirectorBubble")!);
    }

    private static Point Centre(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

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

internal static class ChatDirectorBubbleTestExtensions
{
    public static Control GetLogicalDescendantsOfName(this Control root, string name)
    {
        return Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root)
            .OfType<Control>()
            .First(control => string.Equals(control.Name, name, StringComparison.Ordinal));
    }
}
