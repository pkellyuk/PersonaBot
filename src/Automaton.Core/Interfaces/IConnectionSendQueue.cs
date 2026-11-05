using System.Net.WebSockets;
using Automaton.Core.Models;

namespace Automaton.Core.Interfaces;

/// <summary>Optional host-owned socket serialization, capacity and receive bounds.</summary>
public interface IConnectionSendQueue
{
    event Action<WebSocket, string>? Failed;
    int MaximumMessageBytes { get; }
    Task SendTextAsync(WebSocket socket, string text, ConnectionEnvelope? envelope, CancellationToken token);
    Task SendBinaryAsync(WebSocket socket, byte[] bytes, CancellationToken token);
    void BindPeer(string peer, WebSocket socket, bool relay = false);
    Task WaitForCapacityAsync(string peer, CancellationToken token);
    Task CloseAsync(WebSocket socket);
    void FailPeer(string peer, string reason) { }
    Action<string>? CapturePeerFailure(string peer) => null;
}

public sealed class ConnectionTransportException(string message) : IOException(message);
public sealed class ConnectionRequestCancelledException() : OperationCanceledException("The queued remote request was cancelled before dispatch.");
