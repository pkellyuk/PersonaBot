using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Automaton.Mcp.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Desktop.Services.GroupChat;

/// <summary>
/// The group chat's MCP endpoint on <c>127.0.0.1</c> only (MULTICHAT.md §6.1). Separate from the
/// master server, which listens on every interface and only runs in master mode: this one runs on
/// any desktop with group chat MCP turned on, and nothing off this machine can reach it.
/// </summary>
public sealed class GroupMcpHost : IGroupMcpEndpoint, IAsyncDisposable
{
    private readonly GroupChatService _service;
    private readonly IConfigService _configService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IHost? _host;
    private int _port = GroupChatConfig.DefaultMcpPort;
    private string? _error;

    public GroupMcpHost(GroupChatService service, IConfigService configService)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        GroupChatSettingsEvents.McpSettingsSaved += OnSettingsSaved;
    }

    private void OnSettingsSaved()
    {
        AutomatonDebug.Log("[GROUPMCP] GroupMcpHost.OnSettingsSaved: restarting on the new settings");
        _ = Task.Run(async () =>
        {
            try
            {
                await RestartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[GROUPMCP] GroupMcpHost.OnSettingsSaved: restart failed - {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    public event Action? Changed;

    public bool IsRunning => _host != null;

    public string Url => $"http://127.0.0.1:{_port}/mcp";

    public string? Error => _error;

    public async Task RestartAsync()
    {
        AutomatonDebug.Log("[GROUPMCP] GroupMcpHost.RestartAsync: Entry");
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            var settings = _configService.LoadOrCreateConfig().GroupChat ?? new GroupChatConfig();
            _port = settings.EffectivePort;
            if (!settings.McpEnabled)
            {
                _error = null;
                AutomatonDebug.Log("[GROUPMCP] GroupMcpHost.RestartAsync: Exit - turned off in Settings");
                return;
            }

            await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            Raise();
        }
    }

    private async Task StartCoreAsync()
    {
        var server = new GroupMcpServer(_service);
        var port = _port;
        try
        {
            var host = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHostDefaults(web =>
                {
                    web.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
                    web.Configure(app => app.Run(context => HandleAsync(context, server)));
                })
                .Build();

            await host.StartAsync().ConfigureAwait(false);
            _host = host;
            _error = null;
            AutomatonDebug.Log($"[GROUPMCP] GroupMcpHost.StartCoreAsync: Exit - listening on {Url}");
        }
        catch (Exception ex)
        {
            // Most often the port is taken; the page says so and offers the setting.
            _error = $"Could not listen on 127.0.0.1:{port} - {ex.GetBaseException().Message}";
            AutomatonDebug.LogError($"[GROUPMCP] GroupMcpHost.StartCoreAsync: Exit - {_error}");
        }
    }

    private static async Task HandleAsync(HttpContext context, GroupMcpServer server)
    {
        var request = context.Request;
        if (!string.Equals(request.Path.Value?.TrimEnd('/'), "/mcp", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // The transport spec requires the Origin check, against DNS rebinding: a web page in a
        // browser on this machine must not be able to drive the endpoint.
        var origin = request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
        {
            AutomatonDebug.LogWarning($"[GROUPMCP] GroupMcpHost.HandleAsync: refused a request from origin {origin}");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            // No server-to-client stream is offered: group_wait is how an agent hears news.
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST";
            return;
        }

        string body;
        using (var reader = new StreamReader(request.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }

        McpHttpReply reply;
        try
        {
            reply = await server.HandleAsync(request.Headers.Authorization.ToString(), body, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            AutomatonDebug.Log("[GROUPMCP] GroupMcpHost.HandleAsync: the client went away mid-request");
            return;
        }

        context.Response.StatusCode = reply.Status;
        if (reply.Body == null)
        {
            return;
        }

        context.Response.ContentType = McpHttpReply.JsonContentType;
        await context.Response.WriteAsync(reply.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool IsLocalOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private async Task StopCoreAsync()
    {
        var host = _host;
        _host = null;
        if (host == null)
        {
            return;
        }

        try
        {
            await host.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[GROUPMCP] GroupMcpHost.StopCoreAsync: {ex.GetType().Name}: {ex.Message}");
        }

        host.Dispose();
        AutomatonDebug.Log("[GROUPMCP] GroupMcpHost.StopCoreAsync: stopped");
    }

    private void Raise()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[GROUPMCP] GroupMcpHost: a Changed listener failed - {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        GroupChatSettingsEvents.McpSettingsSaved -= OnSettingsSaved;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
