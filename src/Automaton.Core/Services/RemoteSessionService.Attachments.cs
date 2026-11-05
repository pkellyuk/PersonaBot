using System.Text;
using System.Text.Json;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    // Queue inspection is diagnostic metadata, not another owner of every inline file payload.
    private static string DescribeQueueBody(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Undefined) return string.Empty;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("attachmentProtocolVersion", out var version) || version.ValueKind == JsonValueKind.Null)
            return body.GetRawText();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in body.EnumerateObject())
            {
                if (!property.NameEquals("attachments")) { property.WriteTo(writer); continue; }
                writer.WriteStartArray("attachments");
                if (property.Value.ValueKind == JsonValueKind.Array)
                foreach (var item in property.Value.EnumerateArray().Take(8))
                {
                    writer.WriteStartObject();
                    if (item.ValueKind == JsonValueKind.Object)
                    foreach (var field in item.EnumerateObject())
                    {
                        if (field.Name is not ("id" or "fileName" or "kind" or "mediaType" or "byteSize" or "error")) continue;
                        if (field.Value.ValueKind == JsonValueKind.String)
                        {
                            var text = field.Value.GetString() ?? "";
                            writer.WriteString(field.Name, text.AsSpan(0, Math.Min(text.Length, 256)));
                        }
                        else field.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
