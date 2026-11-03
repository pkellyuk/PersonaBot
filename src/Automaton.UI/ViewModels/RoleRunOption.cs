using System.Windows.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// One role in the "Run roles" menu. It carries its own command, so the menu's template needs
/// nothing from the page above it.
/// </summary>
public sealed record RoleRunOption(string Key, string Name, ICommand Run);
