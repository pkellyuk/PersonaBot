using System.IO.Pipes;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;

namespace Automaton.Cli.Services;

internal static class CliScriptWorker
{
    internal const string Argument = "--cli-script-worker-v1";
    internal sealed record Start(CSharpScriptToolParameters Parameters, ToolContext Context, List<ToolDefinition> Tools, int? RemainingMilliseconds, string HomeDirectory);
    internal sealed record Invocation(string Id, string Arguments);
    internal static async Task<int> RunAsync(string pipeName)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(startup.Token).ConfigureAwait(false);
            var frame = await CliScriptProtocol.ReadAsync(pipe, startup.Token).ConfigureAwait(false);
            if (frame.Kind != "start") throw new IOException("Missing script start frame.");
            var start = frame.Data.Deserialize<Start>() ?? throw new IOException("Missing script start data.");
            // The assigning parent retains the writer lease. Never open the desktop database from a worker.
            AutomatonPaths.ConfigureHomeDirectory(start.HomeDirectory);
            CliDatabaseBootstrap.Configure();
            using var lifetime = new CancellationTokenSource();
            if (start.RemainingMilliseconds is int timeout) lifetime.CancelAfter(Math.Max(1, timeout));
            var client = new Client(pipe, lifetime.Token);
            var registry = new ToolRegistry();
            foreach (var definition in start.Tools) await registry.RegisterAsync(new ProxyTool(definition, client)).ConfigureAwait(false);
            var context = start.Context;
            context.AvailableToolIds = start.Tools.Select(tool => tool.Id).ToArray();
            context.CancellationToken = lifetime.Token;
            context.AskPermissionWithCancellationCallback = async (request, _) => { await client.CallAsync("permission", request).ConfigureAwait(false); };
            context.AskPermissionCallback = request => context.AskPermissionWithCancellationCallback(request, lifetime.Token);
            context.AskQuestionWithCancellationCallback = async (request, _) => (await client.CallAsync("question", request).ConfigureAwait(false)).Deserialize<QuestionResponse>() ?? QuestionResponse.Unanswered();
            context.AskQuestionCallback = request => context.AskQuestionWithCancellationCallback(request, lifetime.Token);
            context.UIMessageCallback = message => client.CallAsync("ui", message).GetAwaiter().GetResult();
            context.ProgressCallback = message => client.CallAsync("progress", message).GetAwaiter().GetResult();
            context.MetadataCallback = (name, metadata) => client.CallAsync("metadata", new { name, metadata }).GetAwaiter().GetResult();
            var writers = new List<CliBoundedTextWriter>();
            var tool = new CSharpScriptTool(new WorkerServices(registry), new()
            {
                AllowRuntimeFallback = false,
                PermissionAlreadyGranted = true,
                ManagedReferencesOnly = true,
                MaximumFormattedValueCharacters = 65536,
                OutputWriterFactory = () => { var writer = new CliBoundedTextWriter(); writers.Add(writer); return writer; }
            });
            var result = await tool.ExecuteAsync(JsonSerializer.Serialize(start.Parameters), context).ConfigureAwait(false);
            result.Metadata["executionHost"] = "cli-worker";
            result.Metadata["stdoutTruncated"] = writers.Count > 0 && writers[0].Truncated;
            result.Metadata["stderrTruncated"] = writers.Count > 1 && writers[1].Truncated;
            result.Metadata["stdoutCharacters"] = writers.Count > 0 ? writers[0].Characters : 0;
            result.Metadata["stderrCharacters"] = writers.Count > 1 ? writers[1].Characters : 0;
            await client.FinishAsync(result).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("CLI script worker failed: " + ex.Message); return 1; }
    }
    private sealed class WorkerServices(ToolRegistry registry) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(IServiceProvider) ? this
            : type == typeof(IToolRegistry) || type == typeof(ToolRegistry) ? registry
            : throw new NotSupportedException($"Live service '{type.FullName}' is unavailable inside an isolated CLI script. Use GetService<IToolRegistry>() for host tools; .NET APIs run in the worker.");
    }
    private sealed class ProxyTool(ToolDefinition definition, Client client) : ITool
    {
        public string Id => definition.Id;
        public string Description => definition.Description;
        public JsonSchema Parameters => definition.Parameters;
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context) => (await client.CallAsync("tool", new Invocation(Id, args)).ConfigureAwait(false)).Deserialize<ToolResult>() ?? throw new IOException("Missing host tool result.");
    }
    private sealed class Client(Stream pipe, CancellationToken token)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _finished;
        internal async Task<JsonElement> CallAsync<T>(string kind, T data)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_finished) throw new IOException("Script bridge is closed.");
                await CliScriptProtocol.WriteAsync(pipe, new(kind, CliScriptProtocol.Json(data)), token).ConfigureAwait(false);
                var response = await CliScriptProtocol.ReadAsync(pipe, token).ConfigureAwait(false);
                if (response.Kind != "reply") throw new IOException("Unexpected script bridge reply.");
                if (!response.Success) throw new InvalidOperationException(response.Error ?? "Host request failed.");
                return response.Data;
            }
            finally { _gate.Release(); }
        }
        internal async Task FinishAsync(ToolResult result)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try { _finished = true; await CliScriptProtocol.WriteAsync(pipe, new("result", CliScriptProtocol.Json(result)), token).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
    }
}
