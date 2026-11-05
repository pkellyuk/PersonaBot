using Automaton.Core.Models;

namespace Automaton.Core.Interfaces;

/// <summary>
/// Optional host policy, evaluated before topology DTO allocation, callbacks and
/// retained-state updates. Implementations must be fast, deterministic and free
/// of I/O or service callbacks. Refusal messages must contain no peer payloads.
/// Hosts that do not supply a policy retain their existing protocol behavior.
/// </summary>
public interface IConnectionTopologyPolicy
{
    bool TryValidate(ConnectionEnvelope envelope, string authenticatedMasterDeviceId, out string? refusal);
}
