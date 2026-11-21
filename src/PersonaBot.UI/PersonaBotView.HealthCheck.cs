using System.Diagnostics;
using Avalonia.Controls;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    internal Machine? InitialHealthCheck { get; set; }
    internal Action<Machine>? OpenMachineForHealthCheck { get; set; }
    private Task? _healthTask;
    private CancellationTokenSource? _healthCancellation;
    private bool _forceColdHealthBoot;

    private Control? HealthReportButton(Machine machine, Action<Action>? leaveSettings = null)
    {
        var folder = Path.Combine(machine.Folder, "HealthChecks");
        if (!Directory.Exists(folder)) return null;
        var report = Directory.EnumerateDirectories(folder).OrderDescending(StringComparer.Ordinal)
            .Select(run => Path.Combine(run, "health-check.log")).FirstOrDefault(File.Exists);
        if (report == null) return null;

        void ShowReport()
        {
            try
            {
                using var stream = new FileStream(report, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                stream.Seek(Math.Max(0, stream.Length - 24000), SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                ShowModal(Loc.Format("Health report · {0}", machine.Name), new TextBox
                {
                    Text = reader.ReadToEnd(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    MinHeight = 260, MaxHeight = 500
                }, maxWidth: 780);
            }
            catch (IOException ex) { SetStatus(Loc.Text("Could not open the health report: ") + ex.Message); }
        }
        return Button(Loc.Text("Health report"), () =>
        {
            if (leaveSettings != null) leaveSettings(ShowReport);
            else ShowReport();
        });
    }

    private Control HealthCheckButton(Machine machine, Action<Action>? leaveSettings = null)
    {
        void Schedule()
        {
            if (OpenMachineForHealthCheck is { } open) open(machine);
            else ScheduleHealthCheck(machine);
        }

        var button = Button(Loc.Text("Health check"), () =>
        {
            if (leaveSettings != null) leaveSettings(Schedule);
            else Schedule();
        });
        button.IsEnabled = !_preview && !_closing && File.Exists(MachineResources.DiskPath(machine));
        ToolTip.SetTip(button, Loc.Text("Stops this VM, boots a small rescue Linux, checks and repairs its disk where possible, then restarts it. Disk diagnostics may be sent to your AI provider."));
        return button;
    }

    internal void ScheduleHealthCheck(Machine machine)
    {
        if (_closing || _preview || !_platform.SupportsHealthCheck || _healthTask is { IsCompleted: false }) return;
        _healthTask = CheckHealthAsync(machine);
    }

    private async Task CheckHealthAsync(Machine machine)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _healthCancellation = cancellation;
        var token = cancellation.Token;
        var claimed = false;
        try
        {
            if (_booting && _bootTask is { } bootTask)
            {
                SetStatus(Loc.Text("Health check queued for when this VM finishes starting."));
                await bootTask.WaitAsync(token);
            }
            if (_closing || _vmChanging || _switchingChat || _installing) return;
            if (_vm != null && (_machine?.Id != machine.Id || !await StopVmAsync())) return;
            token.ThrowIfCancellationRequested();

            _machine = machine;
            _machines ??= new MachineStore(_platform.OriginalMachine);
            _nextMachineId = machine.Id;
            _vmChanging = true;
            claimed = true;
            UpdateVmButtons();

            HealthCheckResult result;
            using (MachineLease.Acquire(machine.Folder))
            {
                result = await _platform.CheckHealthAsync(_settings, machine, SetStatus, token);
                _forceColdHealthBoot = true;
            }
            token.ThrowIfCancellationRequested();
            _vmChanging = false;
            claimed = false;
            await StartVmAsync();
            if (!_closing)
            {
                var state = _vm != null ? Loc.Text("VM restarted.") : Loc.Text("The VM still could not start.");
                SetStatus(state + " " + result.Summary);
                await File.AppendAllTextAsync(result.ReportPath, "\n" + state);
                Trace.WriteLine($"Health check for {machine.Id}: {state} Report: {result.ReportPath}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceWarning("VM health check: " + ex);
            SetStatus(Loc.Text("Health check could not run: ") + ex.Message);
        }
        finally
        {
            _healthCancellation = null;
            if (claimed) _vmChanging = false;
            UpdateVmButtons();
        }
    }
}
