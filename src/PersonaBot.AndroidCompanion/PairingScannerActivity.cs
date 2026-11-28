using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Camera = Android.Hardware.Camera;

[assembly: UsesPermission(Manifest.Permission.Camera)]
[assembly: UsesFeature("android.hardware.camera", Required = false)]
[assembly: UsesFeature("android.hardware.camera.autofocus", Required = false)]

namespace PersonaBot;

// The platform's camera preview keeps the scanner independent of Google Play services.
#pragma warning disable CS0618
[Activity(Label = "Scan pairing code", Exported = false, Theme = "@android:style/Theme.Material.NoActionBar")]
public sealed class PairingScannerActivity : Activity, ISurfaceHolderCallback, Camera.IPreviewCallback
{
    private SurfaceView _preview = null!;
    private TextView _status = null!;
    private Camera? _camera;
    private bool _foreground;
    private bool _scanned;
    private long _nextFrame;
    private int _width;
    private int _height;
    private int _decoding;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Title = Loc.Text("Scan pairing code");
        _status = new TextView(this) { Text = Loc.Text("Point the camera at the QR code on your PC."), TextSize = 18 };
        _status.SetTextColor(Color.White);
        _status.SetPadding(24, 22, 24, 22);
        _preview = new SurfaceView(this);
        _preview.Holder!.AddCallback(this);
        var cancel = new Button(this) { Text = Loc.Text("Cancel") };
        cancel.Click += (_, _) => Finish();
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Color.Rgb(11, 19, 32));
        root.SetFitsSystemWindows(true);
        root.AddView(_status);
        root.AddView(_preview, new LinearLayout.LayoutParams(-1, 0, 1));
        root.AddView(cancel);
        SetContentView(root);
        if (CheckSelfPermission(Manifest.Permission.Camera) != Permission.Granted)
            RequestPermissions([Manifest.Permission.Camera], 1);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _foreground = true;
        StartCamera(_preview.Holder);
    }

    protected override void OnPause()
    {
        _foreground = false;
        StopCamera();
        base.OnPause();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted) StartCamera(_preview.Holder);
        else _status.Text = Loc.Text("Camera access is off. Go back to enter the pairing code.");
    }

    public void SurfaceCreated(ISurfaceHolder holder) => StartCamera(holder);
    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height) => StartCamera(holder);
    public void SurfaceDestroyed(ISurfaceHolder holder) => StopCamera();

    private void StartCamera(ISurfaceHolder? holder)
    {
        if (!_foreground || _scanned || _camera != null || holder?.Surface?.IsValid != true ||
            CheckSelfPermission(Manifest.Permission.Camera) != Permission.Granted) return;
        try
        {
            using var info = new Camera.CameraInfo();
            var cameraId = 0;
            for (; cameraId < Camera.NumberOfCameras; cameraId++)
            {
                Camera.GetCameraInfo(cameraId, info);
                if (info.Facing == global::Android.Hardware.CameraFacing.Back) break;
            }
            if (cameraId == Camera.NumberOfCameras) throw new InvalidOperationException("No rear camera");
            _camera = Camera.Open(cameraId) ?? throw new InvalidOperationException("No rear camera");
            using var parameters = _camera.GetParameters();
            if (parameters == null) throw new InvalidOperationException("Camera settings unavailable");
            parameters.PreviewFormat = ImageFormatType.Nv21;
            if (parameters.SupportedFocusModes?.Contains(Camera.Parameters.FocusModeContinuousPicture) == true)
                parameters.FocusMode = Camera.Parameters.FocusModeContinuousPicture;
            var size = parameters.SupportedPreviewSizes?.Where(size => size.Width >= 640 && size.Height >= 480)
                .OrderBy(size => Math.Abs(size.Width - 1280)).FirstOrDefault();
            if (size != null) parameters.SetPreviewSize(size.Width, size.Height);
            _camera.SetParameters(parameters);
            using var applied = _camera.GetParameters();
            var dimensions = applied?.PreviewSize ?? throw new InvalidOperationException("Camera preview unavailable");
            _width = dimensions.Width;
            _height = dimensions.Height;

            var rotation = WindowManager?.DefaultDisplay?.Rotation switch
            {
                SurfaceOrientation.Rotation90 => 90,
                SurfaceOrientation.Rotation180 => 180,
                SurfaceOrientation.Rotation270 => 270,
                _ => 0
            };
            _camera.SetDisplayOrientation((info.Orientation - rotation + 360) % 360);
            _camera.SetPreviewDisplay(holder);
            _camera.SetPreviewCallback(this);
            _camera.StartPreview();
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException or IOException)
        {
            StopCamera();
            _status.Text = Loc.Text("The camera is unavailable. Go back to enter the pairing code.");
        }
    }

    private void StopCamera()
    {
        var camera = _camera;
        _camera = null;
        if (camera == null) return;
        try
        {
            camera.SetPreviewCallback(null);
            camera.StopPreview();
        }
        catch (Java.Lang.RuntimeException) { }
        finally
        {
            camera.Release();
            camera.Dispose();
        }
    }

    public async void OnPreviewFrame(byte[]? data, Camera? camera)
    {
        if (!_foreground || _scanned || data == null || !ReferenceEquals(camera, _camera) ||
            SystemClock.ElapsedRealtime() < _nextFrame || Interlocked.Exchange(ref _decoding, 1) != 0) return;
        _nextFrame = SystemClock.ElapsedRealtime() + 300;
        var width = _width;
        var height = _height;
        try
        {
            var code = await Task.Run(() => CompanionPairingQr.Decode(data, width, height));
            if (code == null) return;
            RunOnUiThread(() =>
            {
                if (!_foreground || _scanned || !ReferenceEquals(camera, _camera)) return;
                _scanned = true;
                using var result = new Intent().PutExtra("pairing-code", code);
                SetResult(Result.Ok, result);
                Finish();
            });
        }
        finally { Interlocked.Exchange(ref _decoding, 0); }
    }
}
#pragma warning restore CS0618
