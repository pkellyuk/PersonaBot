using System;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Interfaces;

public interface ISlaveScreenViewTransport
{
    event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;
    event EventHandler<ConnectionEnvelope>? EnvelopeReceived;

    Task<bool> WaitForConnectionAsync(TimeSpan timeout);
    Task<bool> SendMessageAsync(string json, TimeSpan timeout);
}
