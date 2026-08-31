using System.Reflection;
using Automaton.Cli.Shell;
using Terminal.Gui;
using Terminal.Gui.Trees;
using TuiApplication = Terminal.Gui.Application;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// UI tests for activating a tree node with the Enter key. Driven headlessly with
/// Terminal.Gui's FakeDriver (same pattern as <see cref="AppShellTests"/>).
/// </summary>
[Collection("Tui")]
public sealed class TreeActivationTests : IDisposable
{
    public TreeActivationTests()
    {
        TuiApplication.Init(new FakeDriver());
    }

    public void Dispose()
    {
        TuiApplication.Shutdown();
    }

    private static void Pump(int iterations = 10)
    {
        for (var i = 0; i < iterations; i++)
        {
            TuiApplication.MainLoop?.MainIteration();
        }
    }

    private static TreeView<ProjectsTreeItem> GetPrivateTree(TreePane pane)
    {
        var field = typeof(TreePane).GetField("_tree", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (TreeView<ProjectsTreeItem>)field.GetValue(pane)!;
    }

    /// <summary>
    /// Core Terminal.Gui behaviour: pressing Enter while the cursor is on an
    /// openable node must raise <c>ObjectActivated</c> on the TreeView.
    /// </summary>
    [Fact]
    public void TreeView_enter_on_openable_node_fires_object_activated()
    {
        var top = TuiApplication.Top;

        var project = new ProjectsTreeItem("proj:1", "My Project", ProjectsTreeNodeType.Project, projectId: "p1", canOpen: true);
        var thread = new ProjectsTreeItem("thread:1", "Thread 1", ProjectsTreeNodeType.LocalThread, projectId: "p1", threadId: "t1", canOpen: true);
        project.Children.Add(thread);

        var tree = new TreeView<ProjectsTreeItem>(new DelegateTreeBuilder<ProjectsTreeItem>(
            node => node.Children,
            node => node.Children.Count > 0))
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill()
        };
        tree.AspectGetter = node => node.DisplayName;
        tree.AddObjects([project]);

        top.Add(tree);
        top.LayoutSubviews();
        tree.SetFocus();
        tree.GoTo(project);

        ProjectsTreeItem? activated = null;
        tree.ObjectActivated += args => activated = args.ActivatedObject;

        top.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        Pump();

        Assert.Same(project, activated);
    }

    /// <summary>
    /// Full path: pressing Enter on a project node in the real <see cref="TreePane"/>
    /// must raise <see cref="TreePane.NodeActivated"/> with that project.
    /// </summary>
    [Fact]
    public void TreePane_enter_on_project_fires_node_activated()
    {
        var top = TuiApplication.Top;
        var pane = new TreePane();
        top.Add(pane);
        top.LayoutSubviews();

        var tree = GetPrivateTree(pane);

        var project = new ProjectsTreeItem("proj:1", "My Project", ProjectsTreeNodeType.Project, projectId: "p1", canOpen: true);
        var thread = new ProjectsTreeItem("thread:1", "Thread 1", ProjectsTreeNodeType.LocalThread, projectId: "p1", threadId: "t1", canOpen: true);
        project.Children.Add(thread);

        tree.ClearObjects();
        tree.AddObjects([project]);
        tree.SetFocus();
        tree.GoTo(project);

        Assert.True(tree.HasFocus, "tree should have focus after SetFocus");
        Assert.True(ReferenceEquals(project, tree.SelectedObject), "cursor should be on the project after GoTo");

        ProjectsTreeItem? objectActivated = null;
        tree.ObjectActivated += args => objectActivated = args.ActivatedObject;
        ProjectsTreeSelection? nodeActivated = null;
        pane.NodeActivated += sel => nodeActivated = sel;

        // Route the key directly to the focused tree, the way the driver dispatches
        // a key to the currently focused view.
        var handled = tree.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        Pump();

        Assert.True(handled, "Enter should be handled by the focused tree");
        Assert.True(ReferenceEquals(project, objectActivated), "ObjectActivated should fire with the project");
        Assert.NotNull(nodeActivated);
        Assert.Equal("p1", nodeActivated!.ProjectId);
        Assert.False(nodeActivated.IsCreateNewThread);
    }
}
