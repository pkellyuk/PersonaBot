using System;
using System.Linq;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Core.Abstracts;

using Debug = AutomatonDebug;

/// <summary>
/// Base class for tool implementations with parameter validation.
/// </summary>
/// <typeparam name="TParameters">Type of the tool parameters.</typeparam>
public abstract class BaseTool<TParameters> : ITool where TParameters : class, new()
{
    public abstract string Id { get; }
    public abstract string Description { get; }
    public abstract JsonSchema Parameters { get; }

    /// <summary>
    /// Validates and parses tool arguments.
    /// </summary>
    /// <param name="args">JSON string arguments.</param>
    /// <returns>Parsed parameters.</returns>
    protected virtual TParameters ParseArguments(string args)
    {
        if (args == null)
        {
            throw new ArgumentNullException(nameof(args));
        }
        
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ParseArguments] Entering with args length: {args.Length}");
        
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            var result = JsonSerializer.Deserialize<TParameters>(args, options);
            
            if (result == null)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[BaseTool.ParseArguments] Failed to parse tool arguments - null result");
                throw new ArgumentException("Failed to parse tool arguments");
            }
            
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ParseArguments] Successfully parsed arguments");
            return result;
        }
        catch (JsonException ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[BaseTool.ParseArguments] Invalid JSON arguments: {ex.Message}");
            throw new ArgumentException($"Invalid JSON arguments: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Executes the tool with validated parameters.
    /// </summary>
    /// <param name="args">Tool arguments as JSON string.</param>
    /// <param name="context">Execution context.</param>
    /// <returns>Tool execution result.</returns>
    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ExecuteAsync] Entering for tool: {Id}");

        try
        {
            // Remote routing: if this tool opted into remote invocation and the caller supplied a
            // non-local deviceId, run it on that device instead. The deviceId is stripped before the
            // args are forwarded so the remote copy of the tool runs locally rather than re-routing.
            if (this is IRemoteInvokable && TryExtractRemoteTarget(args, out var deviceId, out var strippedArgs))
            {
                return await ExecuteRemotelyAsync(deviceId, strippedArgs, context);
            }

            // Validate arguments against schema (simplified validation)
            var parameters = ParseArguments(args);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ExecuteAsync] Executing internal for tool: {Id}");
            var result = await ExecuteInternalAsync(parameters, context);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ExecuteAsync] Completed successfully for tool: {Id}");
            return result;
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[BaseTool.ExecuteAsync] Error executing tool {Id}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Inspects the raw args for a non-empty <c>deviceId</c> that resolves to a different device.
    /// On success returns the resolved peer DeviceId and the args with the deviceId field removed.
    /// Returns false when there is no deviceId, it is empty, or it resolves to this device (in which
    /// case the call runs locally as normal — deviceId, if present, is simply ignored by the tool).
    /// </summary>
    private bool TryExtractRemoteTarget(string args, out string deviceId, out string strippedArgs)
    {
        deviceId = string.Empty;
        strippedArgs = args;

        if (string.IsNullOrWhiteSpace(args))
        {
            return false;
        }

        System.Text.Json.Nodes.JsonObject? obj;
        try
        {
            obj = System.Text.Json.Nodes.JsonNode.Parse(args) as System.Text.Json.Nodes.JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }

        if (obj == null)
        {
            return false;
        }

        // Find the deviceId key case-insensitively.
        var key = obj.Select(kvp => kvp.Key)
            .FirstOrDefault(k => string.Equals(k, "deviceId", StringComparison.OrdinalIgnoreCase));
        if (key == null)
        {
            return false;
        }

        string? rawValue = null;
        try
        {
            rawValue = obj[key]?.GetValue<string>();
        }
        catch (Exception)
        {
            // deviceId present but not a string — treat as absent and let the tool run locally.
        }
        obj.Remove(key);
        strippedArgs = obj.ToJsonString();

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var rpc = RemoteSessionService.Current;
        if (rpc == null)
        {
            throw new InvalidOperationException($"deviceId '{rawValue}' was supplied but remote invocation is unavailable (no active connection service).");
        }

        // Throws with the connected-device list if the name/id can't be matched.
        var resolved = rpc.ResolveDeviceId(rawValue);
        if (string.Equals(resolved, rpc.LocalDeviceId, StringComparison.Ordinal))
        {
            // Target is this device — run locally with the deviceId already stripped.
            return false;
        }

        deviceId = resolved;
        return true;
    }

    private async Task<ToolResult> ExecuteRemotelyAsync(string deviceId, string argsJson, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ExecuteRemotelyAsync] Routing tool '{Id}' to device '{deviceId}'");
        var rpc = RemoteSessionService.Current
            ?? throw new InvalidOperationException("Remote invocation is unavailable (no active connection service).");

        var response = await rpc.InvokeRemoteToolAsync(deviceId, Id, argsJson, cancellationToken: context.CancellationToken);
        if (!string.IsNullOrEmpty(response.Error))
        {
            throw new InvalidOperationException($"Remote tool '{Id}' on device '{deviceId}' failed: {response.Error}");
        }

        if (string.IsNullOrEmpty(response.ResultJson))
        {
            throw new InvalidOperationException($"Remote tool '{Id}' on device '{deviceId}' returned no result.");
        }

        var result = JsonSerializer.Deserialize<ToolResult>(response.ResultJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException($"Remote tool '{Id}' returned an unparseable result.");

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[BaseTool.ExecuteRemotelyAsync] Tool '{Id}' on '{deviceId}' completed");
        return result;
    }

    /// <summary>
    /// Tool implementation with typed parameters.
    /// </summary>
    /// <param name="parameters">Parsed and validated parameters.</param>
    /// <param name="context">Execution context.</param>
    /// <returns>Tool execution result.</returns>
    protected abstract Task<ToolResult> ExecuteInternalAsync(TParameters parameters, ToolContext context);

    /// <summary>
    /// Creates a JSON schema property.
    /// </summary>
    protected static JsonSchemaProperty Property(string type, string description)
    {
        return new JsonSchemaProperty
        {
            Type = type,
            Description = description
        };
    }

    /// <summary>
    /// Creates a JSON schema property with enum values.
    /// </summary>
    protected static JsonSchemaProperty Property(string type, string description, List<string> enumValues)
    {
        return new JsonSchemaProperty
        {
            Type = type,
            Description = description,
            Enum = enumValues
        };
    }

    /// <summary>
    /// Creates a JSON schema for object parameters.
    /// </summary>
    protected static JsonSchema CreateSchema(Dictionary<string, JsonSchemaProperty> properties, List<string>? required = null)
    {
        return new JsonSchema
        {
            Type = "object",
            Properties = properties,
            Required = required ?? new List<string>(),
            AdditionalProperties = false
        };
    }
}