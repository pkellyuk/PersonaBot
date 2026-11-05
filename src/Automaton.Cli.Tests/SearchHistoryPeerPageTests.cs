using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

public sealed partial class SearchHistoryPageTests
{
    [Fact]
    public async Task Peer_search_history_project_filters_and_resume_never_use_a_local_namesake()
    {
        var localQuery = "localOnly" + Guid.NewGuid().ToString("N");
        var local = await Save("Namesake", "Wrong local namesake " + localQuery);
        using var wire = new PeerMemoryWire { StateId = local.StateId };
        await using var app = NewApplication(); AttachMemory(app, wire);
        var context = new ToolContext(); IAIProvider provider = await app.SwitchToSavedChatAsync(_shell.Chat, context, local.StateId);
        app.ConfigureWorkspacePages(_shell, context, () => provider, next => provider = next);
        _shell.Search.SetTarget(wire.Peer, "needle"); _shell.Navigate("search");
        await Until(() => SearchRows.Count == 20 && SearchRows[0].Page.Owner == "peer");
        Key((Key)'f'); await Answer("peer-only-project");
        await Until(() => SearchRows.Count == 20 && SearchRows[0].Request.ProjectId == "peer-only-project");
        Assert.All(SearchRows, row => Assert.Equal("peer", row.Request.Peer!.DeviceId));
        Key(Terminal.Gui.Key.Enter); await Until(() => Current == _shell.History && HistoryRows.Count == 1);
        Assert.Equal("Peer body m0", HistoryRows[0].Message!.Content); Assert.Equal("peer", HistoryRows[0].Page.Owner);
        Key((Key)'c'); await Until(() => HistoryRows.Count == 1 && HistoryRows[0].Page.Store == "chapters");
        Assert.Equal("peer", HistoryRows[0].Request.Peer!.DeviceId);
        var beforeWholeList = HistoryRows[0].Request;
        Key((Key)'f'); await Until(() => HistoryRows.Count == 1 && HistoryRows[0].Request.MessageId == null && !ReferenceEquals(beforeWholeList, HistoryRows[0].Request));
        Assert.Equal("peer", HistoryRows[0].Page.Owner);
        var turns = (CliTurnCoordinator)typeof(CliApplication).GetField("_turns", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = turns.RunAsync(_shell.Chat, context, default, async _ => { entered.TrySetResult(); await finish.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Key((Key)'o'); await Until(() => Footer(_shell.History).Contains("current turn"));
            Assert.Equal(local.StateId, context.ConversationStateId);
            Assert.DoesNotContain(wire.Requests, request => request.Type == ConnectionMessageTypes.SessionInput);
        }
        finally { finish.TrySetResult(); await running; }
        Key((Key)'o'); await Until(() => Current == _shell.Chat && context.ConversationStateId == null);
        Assert.Equal("", context.Directory);
        Assert.Null(typeof(CliApplication).GetField("_persistenceService", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app));
        var slash = typeof(CliApplication).GetMethod("TryHandleSlashCommandAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await ((Task)slash.Invoke(app, ["/history", _shell, _shell.Chat, context, provider])!);
        await Until(() => Current == _shell.History && HistoryRows.Count == 1);
        Assert.Equal("peer", HistoryRows[0].Page.Owner); Assert.Equal(local.StateId, HistoryRows[0].Page.StateId);
        await ((Task)slash.Invoke(app, ["/search " + localQuery, _shell, _shell.Chat, context, provider])!);
        await Until(() => Current == _shell.Search && SearchRows.Count == 1 && SearchRows[0].Page.Owner == "local");
        Assert.Null(SearchRows[0].Request.ProjectId); Assert.Null(SearchRows[0].Request.Peer);
        Assert.Equal(local.StateId, SearchRows[0].Hit!.StateId);
        await ((Task)slash.Invoke(app, ["/search-peer needle", _shell, _shell.Chat, context, provider])!);
        await Until(() => SearchRows.Count == 20 && SearchRows[0].Page.Owner == "peer");
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Unsupported_peer_history_and_a_changed_owner_never_fall_back_to_local_saved_content()
    {
        var local = await Save("Local duplicate", "Do not show for the peer");
        using var wire = new PeerMemoryWire { StateId = local.StateId, Legacy = true };
        await using var app = NewApplication(); AttachMemory(app, wire);
        IAIProvider provider = app.ApplyConversationModelAndEffort(null, null);
        app.ConfigureWorkspacePages(_shell, new ToolContext(), () => provider, next => provider = next);
        _shell.ShowLocalHistory(new(local.StateId, Peer: wire.Peer));
        await Until(() => Rows(_shell.History).Any(row => row.Text.Contains("does not advertise")));
        Assert.Empty(HistoryRows); Assert.Equal(ConnectionMessageTypes.RememberSearch, Assert.Single(wire.Requests).Type);
        wire.Legacy = false;
        _shell.Search.SetTarget(wire.Peer, "peerOnly" + Guid.NewGuid().ToString("N")); _shell.Navigate("search");
        await Until(() => SearchRows.Count == 20 && SearchRows[0].Page.Owner == "peer");
        Key((Key)'l');
        await Until(() => Rows(_shell.Search).Any(row => row.Tag is CliSearchSelection value && value.Page.Owner == "local"));
        Assert.Empty(SearchRows); Assert.Contains("LOCAL", Footer(_shell.Search));
        Key((Key)'d'); await Answer("peer");
        await Until(() => SearchRows.Count == 20 && SearchRows[0].Page.Owner == "peer");
        Assert.Equal(0, wire.LocalCalls);
    }

    private static void AttachMemory(CliApplication app, PeerMemoryWire wire)
    {
        void Set(string name, object value) => typeof(CliApplication).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, value);
        Set("_remoteSessionService", wire.Sessions); Set("_remoteInteractions", wire.Bridge); Set("_remoteConversations", wire.Conversations);
    }
}
