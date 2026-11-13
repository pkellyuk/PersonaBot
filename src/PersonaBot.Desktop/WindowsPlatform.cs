using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>The API key, protected with DPAPI for the current Windows user.</summary>
public sealed class DpapiKeyStore : IKeyStore
{
    public string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), null, DataProtectionScope.CurrentUser));
    }
}

/// <summary>PersonaBot on Windows: Tiny Core Linux in QEMU, with the QEMU path and VM size in the wizard.</summary>
public sealed class WindowsPlatform : IPersonaBotPlatform
{
    private bool _restartVm;
    public WindowsPlatform(bool restartVm = false) => _restartVm = restartVm;
    private TextBox _qemu = new();
    private NumericUpDown _cpus = new() { Minimum = 1, Maximum = 256 };
    private NumericUpDown _ram = new() { Minimum = 1024, Maximum = 131072, Increment = 1024 };
    private NumericUpDown _disk = new() { Minimum = 4, Maximum = 512 };

    public string HostName => "Windows";

    public GuestProfile Profile => GuestProfile.QemuTinyCore;

    public string ApiKeyHint => "API key (encrypted for your Windows account)";

    public bool PreferCompactLayout => false;

    public Task PrepareAsync(Settings settings, Action<string> status, CancellationToken token) => VmImage.PrepareAsync(settings, status, token);

    public IGuestRuntime CreateRuntime(Settings settings)
    {
        var runtime = new QemuRuntime(Settings.VmDirectory, _restartVm);
        _restartVm = false;
        return runtime;
    }

    public async Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token)
    {
        if (runtime is not QemuRuntime vm)
        {
            throw new ArgumentException("The Windows platform runs only its QEMU guest.", nameof(runtime));
        }
        await GuestDesktop.EnsureAsync(vm.Shell, status, token);
        if (!vm.Restored)
        {
            await GuestBrowser.EnsureAsync(vm.Shell, status, token);
        }
    }

    public Control CreateMachineSettings(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _qemu = new TextBox();
        _cpus = new NumericUpDown { Minimum = 1, Maximum = 256 };
        _ram = new NumericUpDown { Minimum = 1024, Maximum = 131072, Increment = 1024 };
        _disk = new NumericUpDown { Minimum = 4, Maximum = 512 };
        _qemu.Text = settings.QemuPath;
        _cpus.Value = settings.CpuCount;
        _ram.Value = settings.MemoryMb;
        _disk.Value = settings.DiskGb;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Label("QEMU executable")); panel.Children.Add(_qemu);
        panel.Children.Add(Label("Virtual CPUs")); panel.Children.Add(_cpus);
        panel.Children.Add(Label("RAM · MB")); panel.Children.Add(_ram);
        panel.Children.Add(Label("Persistent disk · GB")); panel.Children.Add(_disk);
        panel.Children.Add(new TextBlock { Text = "1280 × 800 desktop · software emulation · no Hyper-V changes. Setup downloads Linux and Firefox. No shared Windows folders or host tools. Standard VM networking supports public and local development sites.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        return panel;
    }

    public void ApplyMachineSettings(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.QemuPath = _qemu.Text?.Trim() ?? "";
        settings.CpuCount = (int)(_cpus.Value ?? 2);
        settings.MemoryMb = (int)(_ram.Value ?? 4096);
        settings.DiskGb = (int)(_disk.Value ?? 10);
        ValidateMachine(settings);
    }

    public void ValidateMachine(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!File.Exists(settings.QemuPath) || !Path.GetFileName(settings.QemuPath).Equals("qemu-system-x86_64.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose the installed qemu-system-x86_64.exe executable.");
        }
        if (settings.CpuCount < 1 || settings.CpuCount > 256 || settings.MemoryMb < 1024 || settings.MemoryMb > 131072 || settings.DiskGb < 4 || settings.DiskGb > 512)
        {
            throw new ArgumentException("Use 1–256 CPUs, 1024–131072 MB RAM and 4–512 GB disk.");
        }
    }

    public string MachineSummary(IGuestRuntime runtime) => runtime.CpuCount + " CPUs · 1280 × 800";

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 14, Margin = new Thickness(0, 8, 0, 3), Foreground = Brushes.LightGray };
}
