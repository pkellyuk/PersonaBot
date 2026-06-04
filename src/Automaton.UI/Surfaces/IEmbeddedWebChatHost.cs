using System;
using System.Threading.Tasks;

namespace Automaton.UI.Surfaces;

public interface IEmbeddedWebChatHost
{
    Avalonia.Controls.Control Control { get; }
    Task LoadShellAsync(string html);
    Task PushAsync(string bridgeJson);
    Task ResetAsync();
    event Action<string>? MessageReceived;
}
