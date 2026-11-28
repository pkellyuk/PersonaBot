using System.Diagnostics;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

internal sealed partial class AndroidCompanionHost
{
    private static readonly MouseButton[] PointerButtons = [MouseButton.Left, MouseButton.Right, MouseButton.Middle];

    private static async Task DriveScreenAsync(Stream stream, CompanionControl control, CancellationTokenSource session)
    {
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(session.Token, control.Revoked);
        IGuestInput? input = null;
        var buttons = 0;
        try
        {
            try
            {
                input = control.Screen is BotDisplayScreen botDisplay
                    ? await botDisplay.OpenPhoneInputAsync(lease.Token)
                    : await Task.Run(control.Screen.CreateInput, lease.Token);
                lease.Token.ThrowIfCancellationRequested();
                if (!await control.IsCurrent()) throw new InvalidOperationException();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or System.Net.Sockets.SocketException)
            {
                await AndroidCompanionProtocol.WriteAsync(stream, new CompanionReply(Error: Loc.Text("Could not open input for this display.")),
                    AndroidCompanionProtocol.MaxReplyBytes, lease.Token);
                return;
            }

            await AndroidCompanionProtocol.WriteAsync(stream, new CompanionReply(), AndroidCompanionProtocol.MaxReplyBytes, lease.Token);
            session.CancelAfter(Timeout.InfiniteTimeSpan);
            while (!lease.IsCancellationRequested)
            {
                using var read = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
                read.CancelAfter(TimeSpan.FromSeconds(7));
                var command = await AndroidCompanionProtocol.ReadAsync<CompanionInput>(stream, 8_192, read.Token);
                if (command.Kind == "release" || !await control.IsCurrent()) break;
                lease.Token.ThrowIfCancellationRequested();
                switch (command)
                {
                    case { Kind: "keep-alive" }:
                        break;
                    case { Kind: "pointer", X: >= 0 and <= 1, Y: >= 0 and <= 1, Buttons: >= 0 and <= 7 }:
                        var bounds = control.Screen.ScreenBounds;
                        var point = new ScreenPoint(bounds.X + (int)Math.Round(command.X * Math.Max(0, bounds.Width - 1)),
                            bounds.Y + (int)Math.Round(command.Y * Math.Max(0, bounds.Height - 1)));
                        input.MoveTo(point);
                        for (var i = 0; i < PointerButtons.Length; i++)
                        {
                            var bit = 1 << i;
                            if (((buttons ^ command.Buttons) & bit) == 0) continue;
                            // Track the intended state before writing so cleanup can recover from an interrupted press.
                            var down = (command.Buttons & bit) != 0;
                            if (down) buttons |= bit;
                            input.Button(PointerButtons[i], down);
                            if (!down) buttons &= ~bit;
                            if (i == 0 && !down) control.Click?.Invoke(point.X, point.Y);
                        }
                        break;
                    case { Kind: "scroll", Scroll: >= -12 and <= 12 }:
                        for (var i = 0; i < Math.Abs(command.Scroll) && !lease.IsCancellationRequested; i++)
                            input.Wheel(command.Scroll > 0, horizontal: false);
                        break;
                    case { Kind: "text", Text: { Length: > 0 and <= 1_000 } text }:
                        input.TypeText(text, () => lease.IsCancellationRequested);
                        break;
                    case { Kind: "key", Text: "enter" or "escape" or "tab" or "backspace" or "up" or "down" or "left" or "right" }:
                        input.PressKeys(command.Text);
                        break;
                    default:
                        throw new InvalidDataException("Invalid companion input.");
                }
            }
        }
        finally
        {
            try
            {
                for (var i = 0; input != null && i < PointerButtons.Length; i++)
                {
                    if ((buttons & (1 << i)) == 0) continue;
                    try { input.Button(PointerButtons[i], false); }
                    catch (Exception ex) { Trace.WriteLine($"Phone control could not release a mouse button ({ex.GetType().Name})."); }
                }
                if (input is IAsyncDisposable asyncInput) await asyncInput.DisposeAsync();
                else if (input is IDisposable disposableInput) disposableInput.Dispose();
            }
            finally { await control.Release(); }
        }
    }
}
