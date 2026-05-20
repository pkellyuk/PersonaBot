using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for executing commands on a remote host over SSH using fully managed .NET code.
/// </summary>
public class SshExecTool : BaseTool<SshExecToolParameters>, IRemoteInvokable
{
    private const int DefaultPort = 22;
    private const int DefaultTimeoutMs = 120000;
    private const int MaxTimeoutMs = 600000;

    public override string Id => "ssh_exec";

    public override string Description => "Executes a remote command over SSH on a Linux or Unix-like host using fully managed .NET code. Supports password or private-key authentication. Prefer providing hostKeyFingerprintSha256 to pin the server host key.";

    public override JsonSchema Parameters { get; }

    public SshExecTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["host"] = Property("string", "Remote SSH host name or IP address"),
                ["port"] = Property("integer", "SSH port. Defaults to 22."),
                ["username"] = Property("string", "SSH username"),
                ["password"] = Property("string", "Optional SSH password for password authentication"),
                ["privateKey"] = Property("string", "Optional private key contents in PEM/OpenSSH/PKCS#8 format"),
                ["privateKeyPath"] = Property("string", "Optional path to a private key file on local disk"),
                ["passphrase"] = Property("string", "Optional passphrase for the private key"),
                ["hostKeyFingerprintSha256"] = Property("string", "Recommended SHA256 host key fingerprint to trust, in the same format shown by ssh-keygen, with or without the SHA256: prefix"),
                ["command"] = Property("string", "Remote command to execute"),
                ["timeout"] = Property("integer", "Optional timeout in milliseconds (max 600000). Defaults to 120000."),
                ["description"] = Property("string", "Clear, concise description of what this remote command does in 5-10 words"),
                ["deviceId"] = Property("string", "Optional. Run this ssh_exec from a remote Automaton device instead of locally (i.e. the SSH connection originates on that device). Accepts the device ID (GUID) or the device name. Leave unset to run on this device.")
            },
            new List<string> { "host", "username", "command", "description" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(SshExecToolParameters parameters, ToolContext context)
    {
        Debug.Log(Debug.DEBUG_INFO, $"[SshExecTool.ExecuteInternalAsync] Entering for host: {parameters.Host}");

        ValidateParameters(parameters);

        var port = parameters.Port is > 0 and <= 65535 ? parameters.Port.Value : DefaultPort;
        var timeout = Math.Clamp(parameters.Timeout ?? DefaultTimeoutMs, 1, MaxTimeoutMs);
        var expectedFingerprint = NormalizeFingerprint(parameters.HostKeyFingerprintSha256);

        await CheckPermissionAsync(context, parameters.Host, port, parameters.Command, parameters.Username);

        context.MetadataCallback?.Invoke("ssh_exec", new Dictionary<string, object>
        {
            ["host"] = parameters.Host,
            ["port"] = port,
            ["username"] = parameters.Username,
            ["command"] = parameters.Command,
            ["description"] = parameters.Description,
            ["status"] = "starting"
        });

        var result = await Task.Run(
            () => ExecuteRemoteCommand(parameters, port, timeout, expectedFingerprint),
            context.CancellationToken);

        context.MetadataCallback?.Invoke("ssh_exec", new Dictionary<string, object>
        {
            ["host"] = parameters.Host,
            ["port"] = port,
            ["username"] = parameters.Username,
            ["command"] = parameters.Command,
            ["description"] = parameters.Description,
            ["status"] = "completed",
            ["exitCode"] = result.ExitCode,
            ["hostKeyFingerprintSha256"] = result.HostKeyFingerprintSha256
        });

        var output = new StringBuilder();
        output.AppendLine($"Host: {parameters.Host}:{port}");
        output.AppendLine($"User: {parameters.Username}");
        output.AppendLine($"Host key SHA256: {result.HostKeyFingerprintSha256}");
        output.AppendLine();

        if (!string.IsNullOrWhiteSpace(result.Stdout))
        {
            output.AppendLine("Output:");
            output.AppendLine(result.Stdout);
        }

        if (!string.IsNullOrWhiteSpace(result.Stderr))
        {
            if (output.Length > 0)
            {
                output.AppendLine();
            }

            output.AppendLine("Error output:");
            output.AppendLine(result.Stderr);
        }

        output.AppendLine();
        output.AppendLine($"Exit code: {result.ExitCode}");

        return new ToolResult
        {
            Title = parameters.Description,
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["host"] = parameters.Host,
                ["port"] = port,
                ["username"] = parameters.Username,
                ["command"] = parameters.Command,
                ["exitCode"] = result.ExitCode,
                ["output"] = result.Stdout,
                ["error"] = result.Stderr,
                ["hostKeyFingerprintSha256"] = result.HostKeyFingerprintSha256,
                ["hostKeyPinned"] = expectedFingerprint is not null
            }
        };
    }

    private static void ValidateParameters(SshExecToolParameters parameters)
    {
        if (string.IsNullOrWhiteSpace(parameters.Host))
        {
            throw new ArgumentException("host is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.Username))
        {
            throw new ArgumentException("username is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.Command))
        {
            throw new ArgumentException("command is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.Description))
        {
            throw new ArgumentException("description is required");
        }

        var hasPassword = !string.IsNullOrWhiteSpace(parameters.Password);
        var hasInlineKey = !string.IsNullOrWhiteSpace(parameters.PrivateKey);
        var hasKeyPath = !string.IsNullOrWhiteSpace(parameters.PrivateKeyPath);

        if (!hasPassword && !hasInlineKey && !hasKeyPath)
        {
            throw new ArgumentException("Provide either password, privateKey, or privateKeyPath");
        }
    }

    private static SshExecutionResult ExecuteRemoteCommand(
        SshExecToolParameters parameters,
        int port,
        int timeout,
        string? expectedFingerprint)
    {
        var connectionInfo = CreateConnectionInfo(parameters, port, timeout);
        using var client = new SshClient(connectionInfo);

        string? actualFingerprint = null;
        client.HostKeyReceived += (_, e) =>
        {
            actualFingerprint = e.FingerPrintSHA256;
            e.CanTrust = expectedFingerprint is null || string.Equals(expectedFingerprint, e.FingerPrintSHA256, StringComparison.Ordinal);
        };

        try
        {
            client.Connect();
        }
        catch (SshConnectionException ex) when (expectedFingerprint is not null && actualFingerprint is not null)
        {
            throw new InvalidOperationException(
                $"SSH host key validation failed for {parameters.Host}. Expected SHA256:{expectedFingerprint}, got SHA256:{actualFingerprint}.",
                ex);
        }

        using var command = client.CreateCommand(parameters.Command);
        command.CommandTimeout = TimeSpan.FromMilliseconds(timeout);

        var stdout = command.Execute() ?? string.Empty;
        var stderr = command.Error ?? string.Empty;
        var exitCode = command.ExitStatus ?? -1;

        client.Disconnect();

        return new SshExecutionResult(stdout, stderr, exitCode, actualFingerprint ?? string.Empty);
    }

    private static ConnectionInfo CreateConnectionInfo(SshExecToolParameters parameters, int port, int timeout)
    {
        var authenticationMethods = new List<AuthenticationMethod>();

        if (!string.IsNullOrWhiteSpace(parameters.Password))
        {
            authenticationMethods.Add(new PasswordAuthenticationMethod(parameters.Username, parameters.Password));
        }

        if (!string.IsNullOrWhiteSpace(parameters.PrivateKey) || !string.IsNullOrWhiteSpace(parameters.PrivateKeyPath))
        {
            authenticationMethods.Add(
                new PrivateKeyAuthenticationMethod(
                    parameters.Username,
                    CreatePrivateKeyFile(parameters)));
        }

        if (authenticationMethods.Count == 0)
        {
            throw new ArgumentException("No SSH authentication method could be created");
        }

        return new ConnectionInfo(parameters.Host, port, parameters.Username, authenticationMethods.ToArray())
        {
            Timeout = TimeSpan.FromMilliseconds(timeout)
        };
    }

    private static PrivateKeyFile CreatePrivateKeyFile(SshExecToolParameters parameters)
    {
        if (!string.IsNullOrWhiteSpace(parameters.PrivateKey))
        {
            var keyBytes = Encoding.UTF8.GetBytes(parameters.PrivateKey);
            using var stream = new MemoryStream(keyBytes, writable: false);
            return string.IsNullOrWhiteSpace(parameters.Passphrase)
                ? new PrivateKeyFile(stream)
                : new PrivateKeyFile(stream, parameters.Passphrase);
        }

        if (string.IsNullOrWhiteSpace(parameters.PrivateKeyPath))
        {
            throw new ArgumentException("privateKeyPath is required when privateKey is not provided");
        }

        return string.IsNullOrWhiteSpace(parameters.Passphrase)
            ? new PrivateKeyFile(parameters.PrivateKeyPath)
            : new PrivateKeyFile(parameters.PrivateKeyPath, parameters.Passphrase);
    }

    private static string? NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        var normalized = fingerprint.Trim();
        if (normalized.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["SHA256:".Length..];
        }

        return normalized;
    }

    private static async Task CheckPermissionAsync(
        ToolContext context,
        string host,
        int port,
        string command,
        string username)
    {
        if (context.AskPermissionCallback == null)
        {
            return;
        }

        var request = new PermissionRequest
        {
            Permission = "ssh",
            Patterns = new List<string> { $"{username}@{host}:{port}" },
            Always = new List<string> { $"{username}@{host}:{port}" },
            Metadata = new Dictionary<string, object>
            {
                ["host"] = host,
                ["port"] = port,
                ["username"] = username,
                ["command"] = command
            }
        };

        await context.AskPermissionCallback(request);
    }

    private sealed record SshExecutionResult(
        string Stdout,
        string Stderr,
        int ExitCode,
        string HostKeyFingerprintSha256);
}
