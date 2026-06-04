// Automaton.WebChatPreview
// -------------------------------------------------------------------------
// R1 spike: prove the XCHATWEBVIEW host->web bridge with a real WebView2.
//
// Boots the bundled web Shell (src/Automaton.UI/WebChat/index.html) inside
// a real WebView2 window via Automaton.Desktop.Services.DesktopRuntimeWebViewService
// and then drives a complete chat turn from C# by calling
// window.automaton.applyEvent(...) over the bridge. Each event is serialised
// with System.Text.Json and pushed via ExecuteScriptAsync.
//
// Direction: host -> web only. The web->host command path
// (WebMessageReceived -> window.chrome.webview.postMessage round-trip) is a
// later step and is intentionally not exercised here.
//
// Build / run:
//   dotnet run --project src/Automaton.WebChatPreview
// -------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;
using Automaton.Desktop.Services;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;

namespace Automaton.WebChatPreview;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.WriteLine("=== Automaton WebChatPreview (host->web bridge spike, R1) ===");
        Console.WriteLine();

        try
        {
            var html = LoadIndexHtml();
            if (html is null)
            {
                return 1;
            }

            Console.WriteLine($"[host] index.html: {html.Length} bytes");

            var svc = new DesktopRuntimeWebViewService();

            Console.WriteLine("[host] OpenAsync (HTML, title='Automaton Web Chat (preview)')");
            await svc.OpenAsync(new RuntimeWebViewOpenRequest
            {
                Html = html,
                Title = "Automaton Web Chat (preview)"
            });

            // Give WebView2 a moment to finish loading + script init before we
            // start poking window.automaton.applyEvent.
            Console.WriteLine("[host] Waiting 1500 ms for the shell to initialise...");
            await Task.Delay(1500);

            Console.WriteLine("[host] window.automaton.reset()  (clear canned demo)");
            await svc.ExecuteScriptAsync("window.automaton.reset();");

            // Local helper: serialise an event object and push it over the bridge.
            // Anonymous types give us camelCase-ish property names that match the
            // JS bridge; the @ escape keeps "event" a legal C# identifier while
            // serialising as the JSON key "event".
            async Task Push(object evt)
            {
                var json = JsonSerializer.Serialize(evt);
                await svc.ExecuteScriptAsync($"window.automaton.applyEvent({json});");
                Console.WriteLine($"[host] >> {json}");
            }

            // ---- Web -> host bridge handler (increment 6) -------------------
            // Self-test hook: when the web composer posts a "sendMessage" via
            // window.chrome.webview.postMessage, the raw JSON arrives here and
            // we echo a turn back into the transcript so the round trip is
            // visible end-to-end without a human typing.
            svc.WebMessageReceived += raw =>
            {
                Console.WriteLine($"[host] <<< web->host: {raw}");
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "sendMessage")
                    {
                        var text = doc.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() : "";
                        _ = EchoAsync(text ?? "");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[host] parse error: {ex.Message}");
                }
            };

            async Task EchoAsync(string text)
            {
                const string uId = "h_user_echo";
                const string aId = "h_assistant_echo";
                await Push(new { @event = "MessageStarted", messageId = uId, role = "User" });
                await Task.Delay(80);
                await Push(new { @event = "TextDelta", messageId = uId, text = text });
                await Task.Delay(80);
                await Push(new { @event = "MessageFinished", messageId = uId, finishReason = "stop" });
                await Task.Delay(80);
                await Push(new { @event = "MessageStarted", messageId = aId, role = "Assistant" });
                await Task.Delay(80);
                await Push(new
                {
                    @event = "TextDelta",
                    messageId = aId,
                    text = "Host received via web->host bridge: \"" + text + "\"."
                });
                await Task.Delay(80);
                await Push(new { @event = "MessageFinished", messageId = aId, finishReason = "stop" });
            }

            // ---- Distinct, clearly-C#-driven scripted turn ------------------
            const string hUser = "h_user_1";
            const string h1 = "h_assistant_1";
            const string c1 = "h_call_1";

            Console.WriteLine();
            Console.WriteLine("[host] --- pushing scripted turn ---");

            // 1) User bubble. There is no UserText event in the bridge, so we
            //    open the user turn with MessageStarted and then send the user's
            //    words as a TextDelta on the same messageId (best-effort).
            await Push(new { @event = "MessageStarted", messageId = hUser, role = "User" });
            await Task.Delay(150);
            await Push(new
            {
                @event = "TextDelta",
                messageId = hUser,
                text = "Host bridge check: please demonstrate a tool call and an artifact."
            });
            await Task.Delay(150);

            // 2) Mark the run as busy.
            await Push(new
            {
                @event = "GenerationStatus",
                isBusy = true,
                statusText = "C# host driving"
            });
            await Task.Delay(150);

            // 3) Assistant turn begins.
            await Push(new { @event = "MessageStarted", messageId = h1, role = "Assistant" });
            await Task.Delay(150);

            // 4) Reasoning stream + close.
            await Push(new
            {
                @event = "ReasoningDelta",
                messageId = h1,
                text = "Greet the user, run a ping tool, then mount a canvas artifact."
            });
            await Task.Delay(250);
            await Push(new
            {
                @event = "ReasoningDelta",
                messageId = h1,
                text = " Stay terse."
            });
            await Task.Delay(250);
            await Push(new { @event = "ReasoningClosed", messageId = h1 });
            await Task.Delay(150);

            // 5) Text deltas: a clear "hello from the host" line plus a tiny
            //    markdown line so the renderer has something to format.
            await Push(new
            {
                @event = "TextDelta",
                messageId = h1,
                text = "Hello from the C# host bridge."
            });
            await Task.Delay(150);
            await Push(new { @event = "TextDelta", messageId = h1, text = "\n\n" });
            await Task.Delay(150);
            await Push(new
            {
                @event = "TextDelta",
                messageId = h1,
                text = "## Status\n- bridge: host -> web: ok\n- driver: DesktopRuntimeWebViewService"
            });
            await Task.Delay(200);

            // 6) Tool call: ping, with a tiny args object, then a completion.
            await Push(new
            {
                @event = "ToolCallStarted",
                messageId = h1,
                callId = c1,
                toolName = "ping",
                args = new { host = "csharp" }
            });
            await Task.Delay(400);
            await Push(new
            {
                @event = "ToolCallCompleted",
                callId = c1,
                result = new { ok = true, latencyMs = 12 }
            });
            await Task.Delay(150);

            // 7) Canvas directive: a small self-contained <canvas> animation.
            var pulse = string.Join("\n", new[]
            {
                "<!doctype html><html><head><meta charset=\"utf-8\"><style>",
                "html,body{margin:0;height:100%;background:#0b0b0f;display:flex;",
                "align-items:center;justify-content:center;overflow:hidden}",
                "canvas{background:#0b0b0f;border-radius:8px;display:block}",
                "</style></head><body>",
                "<canvas id=\"c\" width=\"220\" height=\"220\"></canvas>",
                "<script>",
                "(function(){",
                "var c=document.getElementById('c');",
                "var ctx=c.getContext('2d');",
                "var t=0;",
                "function frame(){",
                "  var W=c.width,H=c.height;",
                "  ctx.clearRect(0,0,W,H);",
                "  var r=60+18*Math.sin(t);",
                "  ctx.fillStyle='#7c5cff';",
                "  ctx.beginPath();",
                "  ctx.arc(W/2,H/2,r,0,Math.PI*2);",
                "  ctx.fill();",
                "  t+=0.06;",
                "  requestAnimationFrame(frame);",
                "}",
                "frame();",
                "})();",
                "</script></body></html>"
            });

            await Push(new
            {
                @event = "CanvasDirective",
                messageId = h1,
                payload = new
                {
                    artifactId = "art_pulse_1",
                    artifactType = "html",
                    title = "Host Pulse",
                    op = "Create",
                    content = pulse
                }
            });
            await Task.Delay(250);

            // 8) Finish the assistant turn + drop busy flag.
            await Push(new
            {
                @event = "MessageFinished",
                messageId = h1,
                finishReason = "stop"
            });
            await Task.Delay(100);
            await Push(new
            {
                @event = "GenerationStatus",
                isBusy = false,
                statusText = "Ready"
            });

            // ---- Self-test: simulate the composer posting to the host ----
            Console.WriteLine();
            Console.WriteLine("[host] --- self-test: simulating composer -> host ---");
            await svc.ExecuteScriptAsync("window.chrome.webview.postMessage(JSON.stringify({type:'sendMessage', text:'hello from the composer (simulated)'}));");
            Console.WriteLine("[host] >> injected web->host sendMessage; waiting 1500 ms for echo to render...");
            await Task.Delay(1500);
            Console.WriteLine("[host] --- self-test complete ---");

            // ---- Increment 7: replay recorded SSE through OpenAIStreamDecoder
            // Proves the full pipeline: raw bytes -> OpenAIStreamDecoder ->
            // LlmStreamEvent -> ChatSurfaceEvent -> ChatSurfaceBridge ->
            // window.automaton.applyEvent in the web Shell. Uses the same
            // Push helper shape as the scripted turn but drives every event
            // through the shared bridge serializer instead of an inline anon
            // object, so the bridge is exercised end to end.
            Console.WriteLine();
            Console.WriteLine("[host] --- replaying recorded SSE through OpenAIStreamDecoder ---");

            await svc.ExecuteScriptAsync("window.automaton.reset();");

            // Bridge-driven Push: serialise a ChatSurfaceEvent via the
            // reusable ChatSurfaceBridge and push it as before.
            async Task PushCse(ChatSurfaceEvent cse)
            {
                var json = ChatSurfaceBridge.ToBridgeJson(cse);
                await svc.ExecuteScriptAsync($"window.automaton.applyEvent({json});");
                Console.WriteLine($"[host] >> {json}");
            }

            const string sseMsgId = "h_sse_replay";
            const string sseConvId = "c_sse_replay";

            await PushCse(new GenerationStatus(true, "Replaying recorded SSE"));
            await Task.Delay(150);
            await PushCse(new MessageStarted(sseMsgId, ChatMessage.ChatMessageKind.Assistant));
            await Task.Delay(150);

            // Recorded raw SSE stream for a single assistant turn: two
            // reasoning deltas, a heartbeat blank line, a content delta,
            // a finish line, and the [DONE] sentinel.
            var rawLines = new List<string>
            {
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"Decoding raw bytes...\"}}]}",
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\" almost there.\"}}]}",
                "",
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"This text was DECODED from a raw SSE stream by OpenAIStreamDecoder.\"}}]}",
                "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}",
                "data: [DONE]"
            };

            // Track reasoning-block lifecycle so we can close the thinking
            // block on the Shell the first time a content delta arrives.
            var reasoningSeen = false;
            var reasoningClosedYet = false;

            foreach (var raw in rawLines)
            {
                Console.WriteLine($"[host]   raw: {raw}");

                foreach (var llm in OpenAIStreamDecoder.DecodeLine(raw))
                {
                    Console.WriteLine($"[host]   decoded: {llm.GetType().Name} {llm}");

                    switch (llm)
                    {
                        case ReasoningDeltaEvent r:
                        {
                            var cse = new ReasoningDelta(sseMsgId, r.Text)
                            {
                                ConversationId = sseConvId
                            };
                            await PushCse(cse);
                            reasoningSeen = true;
                            break;
                        }
                        case ContentDeltaEvent c:
                        {
                            if (reasoningSeen && !reasoningClosedYet)
                            {
                                await PushCse(new ReasoningClosed(sseMsgId));
                                reasoningClosedYet = true;
                            }
                            var cse = new TextDelta(sseMsgId, c.Text)
                            {
                                ConversationId = sseConvId
                            };
                            await PushCse(cse);
                            break;
                        }
                        case FinishEvent f:
                        {
                            var cse = new MessageFinished(sseMsgId, f.Reason, null)
                            {
                                ConversationId = sseConvId
                            };
                            await PushCse(cse);
                            break;
                        }
                        case StreamDoneEvent:
                        case UsageEvent:
                        default:
                            // StreamDone/Usage/other LlmStreamEvent subtypes:
                            // intentionally not surfaced to the Shell.
                            break;
                    }

                    await Task.Delay(120);
                }
            }

            await PushCse(new GenerationStatus(false, "Ready"));
            Console.WriteLine("[host] --- recorded-SSE replay complete ---");

            Console.WriteLine();
            Console.WriteLine("[host] scripted turn complete. Bridge events delivered.");
            Console.WriteLine("Preview running -- press Enter to close.");
            Console.ReadLine();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("WebChatPreview FAILED: " + ex);
            return 1;
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    // Locate the bundled web Shell relative to the current working directory.
    // Tries "src/Automaton.UI/WebChat/index.html" first, then walks up a few
    // parents so the preview also runs when launched from src/Automaton.WebChatPreview
    // or its bin/ output. Returns null (and sets exit code 1) if not found.
    private static string? LoadIndexHtml()
    {
        var candidates = new List<string>();
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (var i = 0; i < 6 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "src", "Automaton.UI", "WebChat", "index.html"));
            dir = dir.Parent;
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                Console.WriteLine($"[host] found shell: {path}");
                return File.ReadAllText(path);
            }
        }

        Console.Error.WriteLine("ERROR: could not locate src/Automaton.UI/WebChat/index.html.");
        Console.Error.WriteLine("Searched (current dir and parents):");
        foreach (var path in candidates)
        {
            Console.Error.WriteLine("  - " + path);
        }
        Console.Error.WriteLine("Run this from the repository root (where the top-level src/ lives).");
        Environment.ExitCode = 1;
        return null;
    }
}
