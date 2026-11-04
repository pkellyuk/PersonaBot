using System.Text;
using System.Text.Json.Nodes;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
if (args[0] == "process") { await ProcessFixture.RunAsync(args[1..]); return; }
var mode = args[0]; var record = args[1];
void Log(string kind) => File.AppendAllText(record, new JsonObject { ["pid"] = Environment.ProcessId, ["method"] = kind }.ToJsonString() + "\n");
Log("started");
while (await Console.In.ReadLineAsync() is string line)
{
    if (JsonNode.Parse(line) is not JsonObject request) continue;
    var method = request["method"]?.GetValue<string>() ?? ""; Log(method);
    var id = request["id"]; if (id == null) continue;
    if (method == "tools/call" && mode == "hang") { await Task.Delay(Timeout.InfiniteTimeSpan); break; }
    if (method == "tools/call" && mode == "close-after-call") return;
    if (method == "server/discover" && mode == "legacy-silent") continue;
    JsonObject reply;
    if (method == "server/discover" && mode.StartsWith("legacy", StringComparison.Ordinal))
        reply = new() { ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "legacy" } };
    else
    {
        JsonObject result = method switch
        {
            "server/discover" => new() { ["resultType"] = "complete", ["supportedVersions"] = new JsonArray("2026-07-28"), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() } },
            "initialize" => new() { ["protocolVersion"] = "2025-06-18", ["serverInfo"] = new JsonObject { ["name"] = "Fixture", ["version"] = "1" }, ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() } },
            "tools/list" => new() { ["tools"] = new JsonArray(new JsonObject { ["name"] = "echo", ["description"] = "Echo text", ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } } } }) },
            _ => new() { ["resultType"] = "complete", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request["params"]?["arguments"]?["text"]?.GetValue<string>() ?? "Fixture result" }) }
        };
        if (method == "tools/call" && mode == "image")
            result["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "MCP image" },
                new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable("MCP_FIXTURE_IMAGE")!)) });
        reply = new() { ["result"] = result };
    }
    reply["jsonrpc"] = "2.0"; reply["id"] = id.DeepClone();
    if (mode == "oversize") await Console.Out.WriteLineAsync(new string('x', 9 * 1024 * 1024));
    else await Console.Out.WriteLineAsync(reply.ToJsonString());
    await Console.Out.FlushAsync();
}
if (mode == "ignore-eof") await Task.Delay(Timeout.InfiniteTimeSpan);
