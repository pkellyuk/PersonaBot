using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;

namespace PersonaBot;

/// <summary>
/// A scripted provider for the smoke checks: first asks for a guest screenshot and a guest shell
/// command, then checks that both results (the image and the command's output) came back to it.
/// No paid model is called. Fails if any host tool was offered.
/// </summary>
public sealed class SmokeFixtureProvider : IAIProvider
{
    public const string ShellMarker = "PERSONABOT_MODEL_TOOL_LOOP_OK";
    private bool _called;

    public string Id => "offline-fixture";

    public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
        double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
        Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        System.Diagnostics.Trace.WriteLine($"SmokeFixtureProvider.GenerateResponseAsync enter: {messages.Count} messages, {tools.Count} tools, first call={!_called}");
        if (tools.ContainsKey("powershell") || tools.ContainsKey("remote"))
        {
            System.Diagnostics.Trace.TraceError("SmokeFixtureProvider.GenerateResponseAsync: host tools were offered");
            throw new IOException("Host tools were exposed.");
        }
        if (!_called)
        {
            _called = true;
            System.Diagnostics.Trace.WriteLine("SmokeFixtureProvider.GenerateResponseAsync exit: asking for cu_grid and bash");
            return Task.FromResult(new AIResponse
            {
                ToolCalls =
                [
                    new() { Id = "fixture-screen", Tool = "cu_grid", Arguments = "{}" },
                    new() { Id = "fixture-shell", Tool = "bash", Arguments = "{\"command\":\"echo " + ShellMarker + "\"}" }
                ]
            });
        }
        if (!messages.Any(m => m.Attachments.Count > 0) || !messages.Any(m => m.Role == "tool" && m.Content.Contains(ShellMarker)))
        {
            System.Diagnostics.Trace.TraceError($"SmokeFixtureProvider.GenerateResponseAsync: image={messages.Any(m => m.Attachments.Count > 0)}, shell marker={messages.Any(m => m.Role == "tool" && m.Content.Contains(ShellMarker))}");
            throw new IOException("The provider did not receive the guest image and tool result.");
        }
        System.Diagnostics.Trace.WriteLine("SmokeFixtureProvider.GenerateResponseAsync exit: passed");
        return Task.FromResult(new AIResponse { Text = "Offline provider fixture passed: guest tool calls and image feedback are working." });
    }
}
