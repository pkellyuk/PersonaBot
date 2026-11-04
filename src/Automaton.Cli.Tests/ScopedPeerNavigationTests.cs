using System.Reflection;
using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ScopedPeerNavigationTests
{
    [Fact]
    public void Scoped_tree_skips_local_storage_and_only_exposes_the_selected_peers_chats()
    {
        var topology = Topology();
        using var cache = new RemoteTreeCache(null, topology, selectedPeerId: "selected");
        cache.ApplySnapshotForTest("selected", new RemoteTreeSnapshot {
            Threads = [new() { Id = "chat", Name = "Peer chat", ProjectId = "project", ProjectName = "Remote project" }]
        });
        var reads = 0;
        var roots = ShellTreeModel.Build(null, topology, remoteCache: cache, selectedPeerId: "selected", loadProjects: () => {
            reads++; throw new IOException("Local storage must not be queried in peer-only mode.");
        });
        var nodes = Flatten(roots).ToList();
        Assert.Equal(0, reads);
        Assert.DoesNotContain(nodes, node => node.NodeType is ProjectsTreeNodeType.Project or ProjectsTreeNodeType.LocalThread or ProjectsTreeNodeType.NewThread);
        Assert.Equal(new[] { "settings" }, nodes.Where(node => node.TopLevelAction != null).Select(node => node.TopLevelAction));
        Assert.All(nodes.Where(node => node.RemoteDeviceId != null), node => Assert.Equal("selected", node.RemoteDeviceId));
        var chat = Assert.Single(nodes, node => node.NodeType == ProjectsTreeNodeType.RemoteThread);
        Assert.Equal("chat", ShellTreeModel.ToSelection(chat)!.RemoteStateId);
        Assert.False(Assert.Single(nodes, node => node.Key == "info:peer-only").CanOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Peer_only_scope_is_visible_before_selection_and_hides_unavailable_navigation(bool attachAfterInitialization)
    {
        var previous = SynchronizationContext.Current;
        Tui.Init(new FakeDriver());
        try
        {
            using var shell = new AppShell(attachAfterInitialization ? null : "selected");
            shell.InitializeUi(); Pump();
            if (attachAfterInitialization) { shell.AttachTreeServices(null, Topology(), "selected"); Pump(); }
            var pane = Assert.Single(Tui.Top.Subviews.OfType<TreePane>());
            pane.Refresh(); Pump();
            Assert.Equal("Peer-only chats", pane.Title.ToString());
            var nodes = (List<ProjectsTreeItem>)typeof(TreePane).GetField("_nodes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pane)!;
            Assert.Null(ShellTreeModel.FindNode(nodes, "group:projects"));
            Assert.NotNull(ShellTreeModel.FindNode(nodes, "info:peer-only"));
            shell.LocalToolsReadOnly = () => false; shell.ChangeLocalToolsReadOnly = _ => throw new Exception("Local tools unavailable.");
            var button = Descendants(Tui.Top).OfType<Button>().Single(b => b.Text.ToString() == "Menu");
            button.SetFocus(); button.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers())); Pump();
            var menu = Assert.Single(Tui.Top.Subviews.OfType<ShellActionMenu>());
            var labels = Descendants(menu).OfType<ListView>().Single().Source.ToList().Cast<object>().Select(item => item.ToString()).ToList();
            Assert.Contains("Chat", labels); Assert.Contains("Settings / themes", labels); Assert.Contains("Quit", labels);
            Assert.DoesNotContain("All chats", labels); Assert.DoesNotContain("Projects", labels);
            Assert.Contains("Models", labels); Assert.Contains("Search chats", labels); Assert.Contains("Devices", labels);
            Assert.DoesNotContain(labels, label => label?.StartsWith("Local chat tools:", StringComparison.Ordinal) == true);
        }
        finally { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static DeviceTopologyService Topology()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("relay", [new() { DeviceId = "selected", DeviceName = "Selected peer" }, new() { DeviceId = "other", DeviceName = "Other peer" }]);
        return topology;
    }
    private static void Pump() { for (var i = 0; i < 8; i++) { Tui.Top?.LayoutSubviews(); Tui.MainLoop?.MainIteration(); } }
    private static IEnumerable<View> Descendants(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Descendants(child)));
    private static IEnumerable<ProjectsTreeItem> Flatten(IEnumerable<ProjectsTreeItem> nodes) => nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
}
