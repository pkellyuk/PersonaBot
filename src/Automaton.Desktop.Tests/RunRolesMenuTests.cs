using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using CommunityToolkit.Mvvm.Input;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>The "Run roles" menu in Chat Controls, rendered in the real ChatView.</summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class RunRolesMenuTests
{
    [Fact]
    public Task TheMenuOpens_ListsRoles_RunsTheOnePicked_AndCloses() => Run(() =>
    {
        var viewModel = new MainWindowViewModel { IsChatControlsExpanded = true };
        var view = new ChatView { DataContext = viewModel };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        Pump();

        var button = view.FindControl<Button>("RunRolesButton")!;
        Assert.Equal("Run roles", button.Content);
        var flyout = Assert.IsType<Flyout>(button.Flyout);

        // Opening re-reads the roles; the design-time view model has no config, so none.
        flyout.ShowAt(button);
        Pump();
        Assert.True(flyout.IsOpen);
        Assert.False(viewModel.HasRunnableRoles);

        var ran = new List<string>();
        viewModel.RunnableRoles.Add(new RoleRunOption("critic", "Code Critic (deepseek)", new RelayCommand(() => ran.Add("critic"))));
        Pump();

        var panel = view.FindControl<StackPanel>("RunRolesFlyoutPanel")!;
        var roleButton = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(panel)
            .OfType<Button>()
            .Single(candidate => Equals(candidate.Content, "Code Critic (deepseek)"));
        roleButton.Command!.Execute(roleButton.CommandParameter);
        roleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();

        Assert.Equal(["critic"], ran);
        Assert.False(flyout.IsOpen);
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
