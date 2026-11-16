using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PersonaBot;
using Xunit;

/// <summary>
/// Syslog, as Automaton's: off by default; when on, PersonaBot's own log (its Trace lines) and, if chosen, the machines'
/// logs (QEMU and each guest's console) reach the server.
/// </summary>
public sealed class LoggingTests
{
    [Fact]
    public void SettingsAreCheckedOnlyWhenSyslogIsOn()
    {
        Assert.Null(new LogSettings().Problem());
        Assert.False(new LogSettings().SyslogEnabled);
        Assert.NotNull(new LogSettings { SyslogEnabled = true }.Problem());
        Assert.NotNull(new LogSettings { SyslogEnabled = true, SyslogServer = "10.0.0.5", SyslogPort = 0 }.Problem());
        Assert.NotNull(new LogSettings { SyslogEnabled = true, SyslogServer = "10.0.0.5", MinimumSeverity = "Loud" }.Problem());
        Assert.Null(new LogSettings { SyslogEnabled = true, SyslogServer = "10.0.0.5", MinimumSeverity = "warn" }.Problem());
    }

    [Fact]
    public async Task PersonaBotsLogAndTheMachinesLogsReachTheSyslogServer()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var received = new List<string>();
        try
        {
            PersonaBotLogging.Apply(new LogSettings { SyslogEnabled = true, SyslogServer = "127.0.0.1", SyslogPort = port, AsyncLogging = false, MachineLogs = true });
            Assert.True(PersonaBotLogging.MachineLogsOn);
            Trace.WriteLine("LoggingTests: hello from PersonaBot");
            PersonaBotLogging.Machine("ubuntu-test", "guest", "\u001b[0;31m[ 1218.696] Kernel panic - not syncing: Attempted to kill init!\u001b[0m");
            PersonaBotLogging.Machine("ubuntu-test", "qemu", "WHPX: Failed to set register 00002095");
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!received.Any(r => r.Contains("[qemu ubuntu-test]", StringComparison.Ordinal)))
            {
                var datagram = await server.ReceiveAsync(wait.Token);
                received.Add(Encoding.UTF8.GetString(datagram.Buffer));
            }
        }
        finally
        {
            PersonaBotLogging.Apply(new LogSettings());
        }
        Assert.Contains(received, r => r.Contains("[PersonaBot] LoggingTests: hello from PersonaBot", StringComparison.Ordinal));
        // Tagged with its machine and source, without the terminal's colour codes.
        var panic = Assert.Single(received, r => r.Contains("Kernel panic", StringComparison.Ordinal));
        Assert.Contains("[guest ubuntu-test] [ 1218.696] Kernel panic - not syncing", panic);
        Assert.DoesNotContain('\u001b', panic);
        Assert.False(PersonaBotLogging.MachineLogsOn);
    }

    [Fact]
    public void FailuresAreWarnings()
    {
        Assert.Equal(Automaton.Core.Services.AutomatonDebug.DEBUG_WARNING, PersonaBotLogging.LevelOf("CloudRuntime: x stopped unexpectedly: its Linux kernel crashed"));
        Assert.Equal(Automaton.Core.Services.AutomatonDebug.DEBUG_WARNING, PersonaBotLogging.LevelOf("Setup failed: System.IO.IOException: boom"));
        Assert.Equal(Automaton.Core.Services.AutomatonDebug.DEBUG_INFO, PersonaBotLogging.LevelOf("PersonaBotView.ShowSettingsPanel enter"));
    }
}
