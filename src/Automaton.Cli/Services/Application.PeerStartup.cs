using Automaton.Cli.Pages;
using Automaton.AI.Interfaces;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

public partial class Application
{
    private async Task<IAIProvider> ActivatePeerStartupAsync(AppShell shell, ChatPage chat, ToolContext context,
        IAIProvider provider, CliDeviceCommand startup, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(startup.TimeoutSeconds));
        var trees = shell.RemoteTrees ?? throw new InvalidOperationException("The peer browser was not initialized.");
        chat.SetModelChoices([]);
        chat.SetChatHeader("Choose a peer chat", startup.DeviceId!, "peer", null);
        try
        {
            while (trees.GetSummary(startup.DeviceId!) == null)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var peer = _deviceTopologyService!.Devices.FirstOrDefault(device => device.DeviceId == startup.DeviceId);
                if (peer == null && _deviceTopologyService.MasterDeviceId != null)
                    throw new CliDeviceUnavailableException("The selected peer is not in the relay's current topology. No local chat was opened.");
                if (peer != null && peer.Status?.ToLowerInvariant() is not ("online" or "connected"))
                    throw new CliDeviceUnavailableException("The selected peer is offline. No local chat was opened.");
                trees.RequestDeviceTree(startup.DeviceId!);
                await Task.Delay(500, deadline.Token);
            }
            if (startup.ChatId != null)
            {
                var matches = trees.GetThreads(startup.DeviceId!).Where(thread => thread.StateId == startup.ChatId).ToArray();
                if (matches.Length != 1)
                    throw new CliDeviceUnavailableException("The selected chat is not uniquely advertised by this peer. Choose a chat from its tree.");
                var thread = matches[0];
                var name = _deviceTopologyService!.Devices.FirstOrDefault(device => device.DeviceId == startup.DeviceId)?.DeviceName;
                provider = await SwitchToRemoteConversationAsync(chat, context, provider, startup.DeviceId!, name,
                    thread.StateId, thread.Name, thread.ProjectPath, deadline.Token, thread.ProjectId);
            }
            shell.RevealPeer(startup.DeviceId!, startup.ChatId);
            return provider;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException(); }
    }

    private void RequireLocalSession()
    {
        if (_peerStartup != null)
            throw new InvalidOperationException("This session is scoped to the selected peer. Start 'automaton chat' separately to open local chats.");
    }

    private void RequireSelectedPeer(string peer)
    {
        if (_peerStartup != null && peer != _peerStartup.DeviceId)
            throw new InvalidOperationException("This session can contact only its selected peer. No request was sent.");
    }
}
