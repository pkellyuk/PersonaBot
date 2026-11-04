using System.Net.Security;

namespace Automaton.Core.Interfaces;

/// <summary>Optional host-selected certificate policy, captured for each connection attempt.</summary>
public interface ISlaveCertificatePolicy
{
    RemoteCertificateValidationCallback CreateValidator(Uri endpoint);
}
