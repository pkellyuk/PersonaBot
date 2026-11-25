using System.Net.Sockets;
using System.Security.Authentication;
using Android;
using Android.App;
using Android.Graphics;
using Android.Text;
using Android.Widget;
using AndroidHelper;

[assembly: UsesPermission(Manifest.Permission.Internet)]

namespace PersonaBot;

[Activity(Label = "PersonaBot Screen Preview", MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.NoActionBar")]
public sealed class MainActivity : Activity
{
    private EditText _code = null!;
    private TextView _status = null!;
    private Button _connect = null!;
    private VpsTouchpadView _screen = null!;
    private CancellationTokenSource? _session;

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _code = new EditText(this) { Hint = "Preview code from the PC", InputType = InputTypes.ClassText | InputTypes.TextVariationVisiblePassword };
        _status = new TextView(this) { Text = "Connect on the same Wi-Fi as your PC." };
        _connect = new Button(this) { Text = "Connect" };
        _screen = new VpsTouchpadView(this) { InControl = false };
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var padding = (int)(12 * (Resources?.DisplayMetrics?.Density ?? 1));
        root.SetPadding(padding, padding, padding, padding);
        root.AddView(_code);
        root.AddView(_connect);
        root.AddView(_status);
        root.AddView(_screen, new LinearLayout.LayoutParams(-1, 0, 1));
        SetContentView(root);
        _connect.Click += (_, _) =>
        {
            if (_session != null) Disconnect();
            else Connect();
        };
    }

    private void Connect()
    {
        try
        {
            var endpoint = ScreenPreviewProtocol.ParseCode(_code.Text ?? "");
            var session = new CancellationTokenSource();
            _session = session;
            _status.Text = "Connecting…";
            _code.Enabled = false;
            _connect.Text = "Disconnect";
            _ = Task.Run(() => ViewAsync(endpoint, session));
        }
        catch (FormatException)
        {
            _status.Text = "Enter the full preview code shown on the PC.";
        }
    }

    private async Task ViewAsync((System.Net.IPAddress Address, int Port, byte[] Fingerprint, byte[] Token) endpoint,
        CancellationTokenSource session)
    {
        var token = session.Token;
        var previouslyConnected = false;
        var end = "Disconnected.";
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var client = new TcpClient();
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
                    handshake.CancelAfter(TimeSpan.FromSeconds(8));
                    using var secure = await ScreenPreviewProtocol.ConnectAsync(client, endpoint, handshake.Token);
                    handshake.CancelAfter(Timeout.InfiniteTimeSpan);
                    previouslyConnected = true;
                    await ShowAsync(session, () => _status.Text = "Connected · waiting for screen…");
                    while (!token.IsCancellationRequested)
                    {
                        using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                        read.CancelAfter(TimeSpan.FromSeconds(8));
                        var jpeg = await ScreenPreviewProtocol.ReceiveFrameAsync(secure, read.Token);
                        if (jpeg.Length == 0) continue;
                        var bitmap = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length);
                        if (bitmap == null) throw new InvalidDataException("Invalid JPEG frame.");
                        var handedOff = false;
                        try
                        {
                            await ShowAsync(session, () =>
                            {
                                _screen.SetPicture(bitmap, bitmap.Width, bitmap.Height);
                                handedOff = true;
                                _status.Text = "Live · read only";
                            });
                        }
                        finally { if (!handedOff) bitmap.Dispose(); }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is (IOException or SocketException or OperationCanceledException))
                {
                    if (!previouslyConnected) { end = "Could not connect. Check the code and the PC’s Wi-Fi connection."; break; }
                    await ShowAsync(session, () => { _screen.ClearPicture(); _status.Text = "Connection lost. Reconnecting…"; });
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (AuthenticationException) { end = "The PC’s identity changed. Get a new preview code."; }
        finally
        {
            await ShowAsync(session, () =>
            {
                _session = null;
                _status.Text = end;
                _code.Enabled = true;
                _connect.Text = "Connect";
                _screen.ClearPicture();
            });
            session.Dispose();
        }
    }

    private Task ShowAsync(CancellationTokenSource session, Action show)
    {
        var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            try { if (ReferenceEquals(_session, session)) show(); }
            finally { displayed.TrySetResult(); }
        });
        return displayed.Task;
    }

    private void Disconnect()
    {
        var session = _session;
        _session = null;
        session?.Cancel();
        _screen.ClearPicture();
        _code.Enabled = true;
        _connect.Text = "Connect";
        _status.Text = "Disconnected.";
    }

    protected override void OnStop()
    {
        Disconnect();
        base.OnStop();
    }
}
