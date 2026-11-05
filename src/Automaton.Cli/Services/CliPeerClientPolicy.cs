using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

/// <summary>A single-peer, non-serving CLI client. This is transport admission, not an OS sandbox.</summary>
internal sealed class CliPeerClientPolicy : IConnectionClientPolicy
{
    internal string PeerId { get; }
    internal string ClientId { get; }
    public IReadOnlyList<string> Capabilities => ["topology"];
    public bool AllowBinaryFrames => false;
    internal CliPeerClientPolicy(string peerId, string clientId)
    {
        if (!CliDeviceInspector.Identity(peerId) || !CliDeviceInspector.Identity(clientId) || peerId == clientId)
            throw new ArgumentException("Choose distinct exact peer and client identities.");
        PeerId = peerId; ClientId = clientId;
    }

    public bool AcceptIncoming(ConnectionEnvelope envelope, string master)
    {
        if (envelope.Version != 1 || envelope.TargetDeviceId != null && envelope.TargetDeviceId != ClientId) return false;
        if (envelope.SourceDeviceId == master && envelope.Type is ConnectionMessageTypes.TopologySnapshot or ConnectionMessageTypes.Ping or ConnectionMessageTypes.Pong or ConnectionMessageTypes.Error)
            return true;
        if (envelope.SourceDeviceId != PeerId) return false;
        return envelope.Type is ConnectionMessageTypes.TreeSnapshot or ConnectionMessageTypes.TreeResponse or ConnectionMessageTypes.ConversationUpdated
            or ConnectionMessageTypes.ConversationResponse or ConnectionMessageTypes.SessionOpened or ConnectionMessageTypes.SessionEvent
            or ConnectionMessageTypes.SessionClose or ConnectionMessageTypes.RememberSearchResponse or ConnectionMessageTypes.RememberGetResponse
            or ConnectionMessageTypes.ToolInvokeResponse or ConnectionMessageTypes.ProviderShareResult or ConnectionMessageTypes.InboxAlert
            or ConnectionMessageTypes.Error;
    }

    public bool AcceptOutgoing(ConnectionEnvelope envelope, string? master)
    {
        if (envelope.SourceDeviceId != ClientId || envelope.Version != 1) return false;
        if (envelope.Type is ConnectionMessageTypes.Ping or ConnectionMessageTypes.Pong)
            return envelope.TargetDeviceId == null || envelope.TargetDeviceId == master;
        if (envelope.TargetDeviceId != PeerId) return false;
        return envelope.Type is ConnectionMessageTypes.GetTree or ConnectionMessageTypes.GetConversation or ConnectionMessageTypes.SessionOpen
            or ConnectionMessageTypes.SessionInput or ConnectionMessageTypes.SessionCancel or ConnectionMessageTypes.SessionClose or ConnectionMessageTypes.SessionEvent
            or ConnectionMessageTypes.RememberSearch or ConnectionMessageTypes.RememberGet or ConnectionMessageTypes.ToolInvoke
            or ConnectionMessageTypes.ThreadRename or ConnectionMessageTypes.ConversationStop or ConnectionMessageTypes.ConversationCompact
            or ConnectionMessageTypes.ConversationSetPermissionMode;
    }
}
