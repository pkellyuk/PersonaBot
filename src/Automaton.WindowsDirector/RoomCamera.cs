using Automaton.Core.Services;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace Automaton.WindowsDirector;

/// <summary>One video capture device, as the settings screen and the camera see it.</summary>
/// <param name="Id">The WinRT device id. Opaque, and not stable across sessions.</param>
/// <param name="Name">What the device calls itself. This is what gets stored.</param>
public sealed record RoomCameraDevice(string Id, string Name);

/// <summary>One frame off the camera.</summary>
/// <param name="Jpeg">Encoded JPEG bytes, exactly as the camera produced them.</param>
/// <param name="CapturedAt">When the shutter fired, in UTC.</param>
public sealed record RoomFrame(byte[] Jpeg, DateTime CapturedAt);

/// <summary>
/// The webcam, as a single still every so often.
///
/// Deliberately stills rather than a video stream. Nothing downstream wants thirty frames
/// a second - the model sees at most one frame every several seconds, and a running
/// preview would cost a decode and an upload per frame for pixels nobody looks at.
/// <see cref="LowLagPhotoCapture"/> is exactly this shape: the pipeline is prepared once
/// and each shot is then nearly instant.
///
/// Two rules here are worth knowing before changing anything:
///
/// 1. <b>The device is chosen by name, never by id or index.</b> This is defect 4 in
///    WINDOWSDIRECTOR.md all over again - the microphone this client records from was
///    <c>WaveIn</c> index 4 one week and index 0 the next. WinRT video device ids move for
///    the same reasons (a hub re-enumerating, a driver update), so the name is what is
///    stored and the id is resolved from it at open time.
/// 2. <b>Nothing here throws at the caller.</b> A camera that is switched off, claimed by
///    another application, or blocked by the Windows camera privacy setting is an ordinary
///    Tuesday, not an exceptional condition. Every failure becomes a
///    <see cref="Problem"/> and a null frame, matching how
///    <see cref="WindowsDirectorAudio"/> reports a microphone it could not open.
/// </summary>
public sealed class RoomCamera : IDisposable
{
    /// <summary>
    /// How long a single capture may take before it is abandoned.
    ///
    /// A camera whose driver has wedged does not fail - it simply never completes, and
    /// without a deadline the snapshot timer would stack up awaits against a device that
    /// is never going to answer.
    /// </summary>
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(12);

    /// <summary>
    /// How long the pipeline is given to shut down cleanly before it is abandoned.
    ///
    /// A camera that has just failed is exactly the camera whose <c>FinishAsync</c> will
    /// never complete, so this wait must be bounded. Abandoning the pipeline still
    /// disposes the <see cref="MediaCapture"/>, which is what actually hands the device
    /// back to Windows.
    /// </summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<string> _deviceName;

    /// <summary>
    /// One capture at a time. The snapshot interval and the manual key can both ask
    /// while a shot is in flight, and <see cref="LowLagPhotoCapture"/> is not reentrant.
    /// </summary>
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    private MediaCapture? _capture;
    private LowLagPhotoCapture? _photo;

    /// <summary>The device name the open pipeline belongs to, so a settings change reopens.</summary>
    private string _openedDeviceName = string.Empty;

    private bool _disposed;

    /// <summary>Raised with a human-readable reason whenever a capture could not happen.</summary>
    public event Action<string>? Problem;

    /// <param name="deviceName">
    /// Reads the currently configured camera name. A function rather than a value because
    /// the settings screen can change it while the client is running, and the camera must
    /// notice without being reconstructed.
    /// </param>
    public RoomCamera(Func<string> deviceName)
    {
        AutomatonDebug.LogInfo("RoomCamera: Constructor entry");

        _deviceName = deviceName ?? throw new ArgumentNullException(nameof(deviceName));

        AutomatonDebug.LogInfo("RoomCamera: Constructor exit");
    }

    /// <summary>True while a capture pipeline is open and ready to shoot.</summary>
    public bool IsOpen => _photo != null;

    /// <summary>
    /// Every video capture device Windows can currently see.
    ///
    /// Returns an empty list rather than throwing when enumeration fails, because the
    /// only caller is the settings screen and "no cameras" is the honest thing to show
    /// when we could not find out.
    /// </summary>
    public static async Task<IReadOnlyList<RoomCameraDevice>> ListDevicesAsync()
    {
        AutomatonDebug.LogInfo("RoomCamera.ListDevicesAsync: Entry");

        try
        {
            var found = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (found == null)
            {
                AutomatonDebug.LogWarning("RoomCamera.ListDevicesAsync: Exit - enumeration returned null");
                return [];
            }

            var devices = new List<RoomCameraDevice>();
            foreach (var device in found)
            {
                if (device == null || string.IsNullOrWhiteSpace(device.Id))
                {
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name;
                devices.Add(new RoomCameraDevice(device.Id, name));
            }

            AutomatonDebug.LogInfo(
                $"RoomCamera.ListDevicesAsync: Exit - {devices.Count} camera(s): " +
                string.Join(", ", devices.Select(device => device.Name)));
            return devices;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RoomCamera.ListDevicesAsync: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Takes one still, opening the camera first if it is not already open.
    ///
    /// Returns null and raises <see cref="Problem"/> for every failure, including "no
    /// camera is configured" - which is the default state and therefore must not be noisy
    /// in the log.
    /// </summary>
    public async Task<RoomFrame?> CaptureAsync()
    {
        AutomatonDebug.LogInfo("RoomCamera.CaptureAsync: Entry");

        if (_disposed)
        {
            AutomatonDebug.LogWarning("RoomCamera.CaptureAsync: Exit - disposed");
            return null;
        }

        var wanted = _deviceName();
        if (string.IsNullOrWhiteSpace(wanted))
        {
            AutomatonDebug.Log("RoomCamera.CaptureAsync: Exit - no camera configured");
            return null;
        }

        // Waiting behind an in-flight shot would let the interval timer queue captures
        // against a slow camera. The one already running produces the frame; a second
        // request for the same moment has nothing to add.
        if (!await _captureGate.WaitAsync(TimeSpan.Zero))
        {
            AutomatonDebug.Log("RoomCamera.CaptureAsync: Exit - a capture is already running");
            return null;
        }

        // Set when the pipeline has to be torn down. The teardown deliberately happens
        // after the gate is released: closing a wedged camera can take seconds or hang
        // outright, and doing it under the gate is what turned one failed capture into a
        // camera this process held until it exited.
        var wedged = false;

        try
        {
            if (!await EnsureOpenAsync(wanted))
            {
                AutomatonDebug.LogWarning("RoomCamera.CaptureAsync: Exit - the camera could not be opened");
                return null;
            }

            var jpeg = await ShootAsync();
            if (jpeg == null || jpeg.Length == 0)
            {
                Report("The camera returned an empty frame.");
                AutomatonDebug.LogWarning("RoomCamera.CaptureAsync: Exit - empty frame");
                return null;
            }

            AutomatonDebug.LogInfo($"RoomCamera.CaptureAsync: Exit - {jpeg.Length} byte(s) from '{_openedDeviceName}'");
            return new RoomFrame(jpeg, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            // A wedged pipeline stays wedged, so it is torn down rather than retried
            // against. The next capture opens a fresh one.
            AutomatonDebug.LogError($"RoomCamera.CaptureAsync: {ex.GetType().Name}: {ex.Message}");
            Report($"The camera failed: {ex.Message}");
            wedged = true;
            return null;
        }
        finally
        {
            _captureGate.Release();

            if (wedged)
            {
                // Not awaited, and it must not be: this runs in a finally on the way out
                // of a failed capture, and the next interval tick will find the camera
                // closed and open a fresh one.
                _ = CloseAsync();
            }
        }
    }

    /// <summary>
    /// Drops the pipeline, so the next capture reopens. Used when settings change and
    /// whenever a capture has failed.
    ///
    /// Bounded at every step. The original version waited on <c>FinishAsync</c> with no
    /// timeout, and a camera whose driver had wedged never completed it - which left the
    /// capture gate held, every later snapshot silently skipped, and the device claimed by
    /// this process until it exited. The whole point of closing is to give the camera
    /// back, so no part of closing may be able to wait for ever.
    /// </summary>
    public async Task CloseAsync()
    {
        // Taken and cleared first, so a capture starting while this runs opens a fresh
        // pipeline rather than racing the one being torn down.
        var photo = _photo;
        var capture = _capture;
        var device = _openedDeviceName;

        _photo = null;
        _capture = null;
        _openedDeviceName = string.Empty;

        if (photo == null && capture == null)
        {
            return;
        }

        AutomatonDebug.LogInfo($"RoomCamera.CloseAsync: Entry - device='{device}'");

        if (photo != null)
        {
            try
            {
                var finish = photo.FinishAsync().AsTask();
                if (await Task.WhenAny(finish, Task.Delay(CloseTimeout)) != finish)
                {
                    AutomatonDebug.LogWarning(
                        $"RoomCamera.CloseAsync: '{device}' did not finish within {CloseTimeout.TotalSeconds}s, " +
                        "abandoning it and disposing the capture anyway");
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"RoomCamera.CloseAsync: finishing the photo pipeline failed: {ex.Message}");
            }
        }

        try
        {
            // This is what actually returns the device to Windows, so it happens whether
            // or not the pipeline shut down tidily.
            capture?.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"RoomCamera.CloseAsync: disposing the capture failed: {ex.Message}");
        }

        AutomatonDebug.LogInfo("RoomCamera.CloseAsync: Exit");
    }

    /// <summary>
    /// Closes without awaiting, for callers on the game loop.
    ///
    /// The render thread must not block for seconds on a camera, and nothing it does next
    /// depends on the close having finished.
    /// </summary>
    public void Close()
    {
        _ = CloseAsync();
    }

    /// <summary>
    /// Opens the named camera, reusing an already-open pipeline for the same name.
    ///
    /// Reuse is the whole point: <see cref="MediaCapture.InitializeAsync()"/> costs about a
    /// second and turns the camera indicator light on. Doing it per snapshot would leave
    /// the light blinking every few seconds, which reads as spyware rather than as a
    /// feature the user asked for.
    /// </summary>
    private async Task<bool> EnsureOpenAsync(string wantedName)
    {
        if (string.IsNullOrWhiteSpace(wantedName))
        {
            AutomatonDebug.LogError("RoomCamera.EnsureOpenAsync: wantedName is null or empty");
            return false;
        }

        if (_photo != null && string.Equals(_openedDeviceName, wantedName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_photo != null)
        {
            AutomatonDebug.LogInfo(
                $"RoomCamera.EnsureOpenAsync: the configured camera changed from '{_openedDeviceName}' to '{wantedName}'");

            // Awaited here, unlike the fire-and-forget failure path: the old camera must
            // have let go before the new one is opened, or the second open contends with
            // the first and both fail.
            await CloseAsync();
        }

        AutomatonDebug.LogInfo($"RoomCamera.EnsureOpenAsync: Entry - opening '{wantedName}'");

        var devices = await ListDevicesAsync();
        var device = devices.FirstOrDefault(
            candidate => string.Equals(candidate.Name, wantedName, StringComparison.OrdinalIgnoreCase));

        if (device == null)
        {
            // Named, not counted: "camera 2 is missing" sends the user hunting through a
            // list they cannot see, where the name tells them immediately which device to
            // plug back in.
            Report($"The camera '{wantedName}' is not present. {DescribeAvailable(devices)}");
            AutomatonDebug.LogWarning($"RoomCamera.EnsureOpenAsync: Exit - '{wantedName}' is not among {devices.Count} device(s)");
            return false;
        }

        var capture = new MediaCapture();
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = device.Id,

                // Video only. Initialising audio here would open the microphone, and the
                // microphone already has one owner at a time shared between the wake
                // recognizer and dictation - a third claimant would break both.
                StreamingCaptureMode = StreamingCaptureMode.Video,
                PhotoCaptureSource = PhotoCaptureSource.Auto
            });

            _photo = await capture.PrepareLowLagPhotoCaptureAsync(ImageEncodingProperties.CreateJpeg());
            _capture = capture;
            _openedDeviceName = wantedName;

            AutomatonDebug.LogInfo($"RoomCamera.EnsureOpenAsync: Exit - '{wantedName}' is open");
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            // Its own catch because its fix is a Windows setting, not anything in this
            // application, and saying so is the difference between a two-click fix and an
            // evening lost to a driver hunt.
            capture.Dispose();
            AutomatonDebug.LogError($"RoomCamera.EnsureOpenAsync: access denied: {ex.Message}");
            Report(
                "Windows refused access to the camera. Turn on Settings, Privacy and security, " +
                "Camera, and allow desktop apps to access it.");
            return false;
        }
        catch (Exception ex)
        {
            capture.Dispose();
            AutomatonDebug.LogError($"RoomCamera.EnsureOpenAsync: {ex.GetType().Name}: {ex.Message}");
            Report($"The camera '{wantedName}' could not be opened: {ex.Message}");
            return false;
        }
    }

    /// <summary>Fires the shutter and reads the encoded frame out of the WinRT stream.</summary>
    private async Task<byte[]?> ShootAsync()
    {
        var photo = _photo;
        if (photo == null)
        {
            AutomatonDebug.LogError("RoomCamera.ShootAsync: the photo pipeline is null");
            return null;
        }

        using var deadline = new CancellationTokenSource(CaptureTimeout);
        var captured = await photo.CaptureAsync().AsTask(deadline.Token);
        if (captured?.Frame == null)
        {
            AutomatonDebug.LogWarning("RoomCamera.ShootAsync: the capture produced no frame");
            return null;
        }

        using var frame = captured.Frame;
        var size = frame.Size;
        if (size == 0 || size > int.MaxValue)
        {
            AutomatonDebug.LogWarning($"RoomCamera.ShootAsync: implausible frame size {size}");
            return null;
        }

        // Read through WinRT's own DataReader rather than a .NET stream adapter: the
        // buffer-to-array extensions that used to bridge the two are no longer part of
        // the BCL, and this needs no bridge at all.
        using var reader = new DataReader(frame.GetInputStreamAt(0));
        await reader.LoadAsync((uint)size).AsTask(deadline.Token);

        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static string DescribeAvailable(IReadOnlyList<RoomCameraDevice> devices)
    {
        if (devices == null || devices.Count == 0)
        {
            return "Windows can see no cameras at all.";
        }

        return $"Windows can see: {string.Join(", ", devices.Select(device => device.Name))}.";
    }

    private void Report(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            AutomatonDebug.LogWarning("RoomCamera.Report: reason is null or empty");
            return;
        }

        try
        {
            Problem?.Invoke(reason);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RoomCamera.Report: a subscriber threw: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        AutomatonDebug.LogInfo("RoomCamera.Dispose: Entry");

        _disposed = true;

        // Bounded by CloseTimeout inside CloseAsync, so shutdown cannot hang on a camera
        // that has stopped answering.
        try
        {
            CloseAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"RoomCamera.Dispose: closing failed: {ex.Message}");
        }

        _captureGate.Dispose();

        AutomatonDebug.LogInfo("RoomCamera.Dispose: Exit");
    }
}
