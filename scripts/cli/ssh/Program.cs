using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Renci.SshNet;
using Renci.SshNet.Common;

var root = Path.GetFullPath(args[0]);
AutomatonPaths.ConfigureHomeDirectory(Path.Combine(root, "profile"));
ConfigDatabase.ConfigureDatabaseFileName("configcli.db");
using var ready = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "ready.json")));
var port = ready.RootElement.GetProperty("port").GetInt32();
var fingerprint = ready.RootElement.GetProperty("fingerprint").GetString()!;
if (typeof(SshClient).Assembly.GetName().Version?.Major != 2026) throw new Exception("Acceptance must run against the CLI's SSH.NET 2026 graph.");
var tool = new SshExecTool(); var checks = new List<string>(); var permissions = 0;
var context = new ToolContext { Directory = root, AskPermissionCallback = _ => { permissions++; return Task.CompletedTask; } };
string Request(string command = "fixture-ok", string? pin = null, bool key = false, string password = "fixture-only", int timeout = 3000) => JsonSerializer.Serialize(new
{
    host = "127.0.0.1", port, username = "fixture", password = key ? null : password,
    privateKeyPath = key ? Path.Combine(root, "client-key") : null,
    hostKeyFingerprintSha256 = pin ?? "SHA256:" + fingerprint, command, timeout, description = "Inspect loopback SSH fixture only"
});
void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
var passwordResult = await tool.ExecuteAsync(Request(), context);
Require(passwordResult.Output.Contains("unicode α") && passwordResult.Output.Contains("fixture stderr"), "Password exec stdout/stderr changed.");
Require(Convert.ToInt32(passwordResult.Metadata["exitCode"]) == 0 && (bool)passwordResult.Metadata["hostKeyPinned"], "Exit/pin metadata changed."); checks.Add("password exec/Unicode/stderr/metadata");
var keyResult = await tool.ExecuteAsync(Request(key: true), context); Require(keyResult.Output.Contains("fixture stdout"), "Private key compatibility failed."); checks.Add("private-key authentication");
var nonzero = await tool.ExecuteAsync(Request("fixture-exit7"), context); Require(Convert.ToInt32(nonzero.Metadata["exitCode"]) == 7, "Nonzero exit status was lost."); checks.Add("nonzero exit");
try { await tool.ExecuteAsync(Request(pin: "SHA256:incorrect-fixture-pin"), context); throw new Exception("Wrong pin was accepted."); }
catch (InvalidOperationException ex) when (ex.Message.Contains("host key validation failed")) { checks.Add("host-key mismatch refusal"); }
try { await tool.ExecuteAsync(Request(password: "incorrect"), context); throw new Exception("Wrong authentication was accepted."); }
catch (SshAuthenticationException) { checks.Add("authentication rejection"); }
context.AskPermissionCallback = _ => throw new UnauthorizedAccessException("Fixture human denial");
try { await tool.ExecuteAsync(Request(), context); throw new Exception("Denied SSH permission was ignored."); }
catch (UnauthorizedAccessException) { checks.Add("permission denial before connection"); }
context.AskPermissionCallback = _ => Task.CompletedTask;
var elapsed = Stopwatch.StartNew();
try { await tool.ExecuteAsync(Request("fixture-wait", timeout: 500), context); throw new Exception("Command timeout was ignored."); }
catch (SshOperationTimeoutException) { Require(elapsed.Elapsed < TimeSpan.FromSeconds(6), "Command deadline did not bound completion."); checks.Add("command timeout/disposal"); }
var commands = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(Path.Combine(root, "commands.json")))!;
Require(commands.Length == 4, "A rejected request reached execution or work replayed.");
Console.WriteLine(JsonSerializer.Serialize(new { version = 1, sshAssembly = typeof(SshClient).Assembly.GetName().Version!.ToString(), loopbackOnly = true, checks, permissions, commands = commands.Length }));
