using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Increment 9 (XCHATWEBVIEW) "Open Web Chat" command: resolves the
/// Desktop-side <see cref="ILiveWebChatController"/> out of the shared
/// <see cref="IServiceProvider"/> and asks it to open the live web Shell
/// in the existing WebView2 window. The default chat UI is left
/// untouched; this only adds a button to launch the in-app web chat
/// surface when the user explicitly asks for it.
/// </summary>
public partial class MainWindowViewModel
{
    [RelayCommand]
    private async Task OpenLiveWebChat()
    {
        var controller = _serviceProvider?.GetService<ILiveWebChatController>();
        if (controller is null)
        {
            AutomatonDebug.Log("[WebChat] controller unavailable");
            return;
        }

        await controller.OpenAsync();
    }
}
