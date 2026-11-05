using Automaton.Core.Models;

namespace Automaton.Core.Interfaces;

/// <summary>Optional client-only transport admission. Hosts that supply no policy retain existing behavior.</summary>
public interface IConnectionClientPolicy
{
    IReadOnlyList<string> Capabilities { get; }
    bool AllowBinaryFrames { get; }
    bool AcceptIncoming(ConnectionEnvelope envelope, string authenticatedMasterDeviceId);
    bool AcceptOutgoing(ConnectionEnvelope envelope, string? authenticatedMasterDeviceId);
}
