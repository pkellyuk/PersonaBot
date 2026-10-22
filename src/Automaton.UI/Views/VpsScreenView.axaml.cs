using System;
using System.Collections.Generic;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Automaton.UI.Views;

/// <summary>The VPS's screen, for the Computer pane and its pop-out window (XVPS.md §4.4, §4.5).</summary>
public partial class VpsScreenView : UserControl
{
    public VpsScreenView()
    {
        InitializeComponent();
        HookSurface();
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    // ============================================================================
    // VPS SCREEN SURFACE (XVPS.md §4.4)
    //
    // While Operator has control of the VPS, his mouse and keyboard on the Computer pane's picture go
    // to the guest. The surface is a Canvas the size of the VPS screen inside a Viewbox, so a
    // pointer position relative to it is already in VPS pixels, whatever the pane's scale.
    // ============================================================================

    private void HookSurface()
    {
        var surface = Surface;
        if (surface == null)
        {
            AutomatonDebug.LogWarning("[VpsScreenView] HookSurface: no VPS surface in the template");
            return;
        }

        surface.PointerPressed += OnVpsSurfacePointer;
        surface.PointerMoved += OnVpsSurfacePointer;
        surface.PointerReleased += OnVpsSurfacePointer;
        surface.PointerWheelChanged += OnVpsSurfaceWheel;
        // Tunnel, so Tab and the arrows reach the VPS before Avalonia uses them to move focus.
        surface.AddHandler(InputElement.KeyDownEvent, OnVpsSurfaceKeyDown, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.TextInputEvent, OnVpsSurfaceTextInput, RoutingStrategies.Tunnel);
    }

    private void OnVpsSurfacePointer(object? sender, PointerEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || !vm.IsOperatorOnVps || sender is not Visual surface)
        {
            return;
        }

        var point = e.GetCurrentPoint(surface);
        if (e is PointerPressedEventArgs)
        {
            // Keyboard input follows the mouse onto the picture.
            Surface.Focus();
            e.Pointer.Capture(Surface);
        }
        else if (e is PointerReleasedEventArgs && !AnyButton(point.Properties))
        {
            e.Pointer.Capture(null);
        }

        vm.SendVpsOperatorPointer(point.Position.X, point.Position.Y, Buttons(point.Properties));
        e.Handled = true;
    }

    private void OnVpsSurfaceWheel(object? sender, PointerWheelEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || !vm.IsOperatorOnVps || sender is not Visual surface)
        {
            return;
        }

        var point = e.GetCurrentPoint(surface);
        var notches = e.Delta.Y == 0 ? 0 : Math.Sign(e.Delta.Y) * Math.Max(1, (int)Math.Round(Math.Abs(e.Delta.Y)));
        vm.SendVpsOperatorWheel(point.Position.X, point.Position.Y, Buttons(point.Properties), notches);
        e.Handled = true;
    }

    private void OnVpsSurfaceKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || !vm.IsOperatorOnVps)
        {
            return;
        }

        var combination = VpsKeyCombination(e.Key, e.KeyModifiers);
        if (combination != null && vm.SendVpsOperatorKeys(combination))
        {
            e.Handled = true;
        }
    }

    private void OnVpsSurfaceTextInput(object? sender, TextInputEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || !vm.IsOperatorOnVps || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        vm.SendVpsOperatorText(e.Text);
        e.Handled = true;
    }

    /// <summary>
    /// The key as the VPS's key names have it, for keys that are not plain typing: Enter, Tab,
    /// arrows, F-keys and the like, and any key held with Ctrl, Alt or Win. Null for printable
    /// keys pressed alone or with Shift - those arrive as text, already in Operator's own layout.
    /// </summary>
    private static string? VpsKeyCombination(Key key, KeyModifiers modifiers)
    {
        var name = key switch
        {
            Key.Enter => "enter",
            Key.Tab => "tab",
            Key.Escape => "esc",
            Key.Back => "backspace",
            Key.Delete => "delete",
            Key.Insert => "insert",
            Key.Home => "home",
            Key.End => "end",
            Key.PageUp => "pageup",
            Key.PageDown => "pagedown",
            Key.Up => "up",
            Key.Down => "down",
            Key.Left => "left",
            Key.Right => "right",
            >= Key.F1 and <= Key.F12 => "f" + (key - Key.F1 + 1),
            _ => null
        };

        var chord = (modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        if (name == null && chord)
        {
            name = key switch
            {
                >= Key.A and <= Key.Z => ((char)('a' + (key - Key.A))).ToString(),
                >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
                Key.Space => "space",
                Key.OemMinus => "-",
                Key.OemPlus => "=",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                _ => null
            };
        }

        if (name == null)
        {
            return null;
        }

        var parts = new List<string>();
        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            parts.Add("ctrl");
        }

        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            parts.Add("alt");
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            parts.Add("shift");
        }

        if (modifiers.HasFlag(KeyModifiers.Meta))
        {
            parts.Add("win");
        }

        parts.Add(name);
        return string.Join("+", parts);
    }

    private static int Buttons(PointerPointProperties properties) =>
        (properties.IsLeftButtonPressed ? 1 : 0) | (properties.IsRightButtonPressed ? 2 : 0) | (properties.IsMiddleButtonPressed ? 4 : 0);

    private static bool AnyButton(PointerPointProperties properties) =>
        properties.IsLeftButtonPressed || properties.IsRightButtonPressed || properties.IsMiddleButtonPressed;
}
