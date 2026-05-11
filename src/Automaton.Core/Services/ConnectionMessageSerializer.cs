using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public static class ConnectionMessageSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize<TBody>(string type, string sourceDeviceId, TBody body, string? targetDeviceId = null, string? replyTo = null, string? envelopeId = null)
    {
        AutomatonDebug.Log($"ConnectionMessageSerializer.Serialize: Entry - type={type}, sourceDeviceId={sourceDeviceId}, targetDeviceId={targetDeviceId}");
        var envelope = CreateEnvelope(type, sourceDeviceId, body, targetDeviceId, replyTo, envelopeId);
        var result = JsonSerializer.Serialize(envelope, JsonOptions);
        AutomatonDebug.Log($"ConnectionMessageSerializer.Serialize: Exiting - envelopeId={envelope.Id}");
        return result;
    }

    public static ConnectionEnvelope CreateEnvelope<TBody>(string type, string sourceDeviceId, TBody body, string? targetDeviceId = null, string? replyTo = null, string? envelopeId = null)
    {
        var bodyElement = JsonSerializer.SerializeToElement(body, JsonOptions);
        return new ConnectionEnvelope
        {
            Type = type,
            Id = envelopeId ?? Guid.NewGuid().ToString(),
            SourceDeviceId = sourceDeviceId,
            TargetDeviceId = targetDeviceId,
            ReplyTo = replyTo,
            TsUtc = DateTime.UtcNow,
            Body = bodyElement,
            Checksum = Crc32.Compute(bodyElement)
        };
    }

    public static string Serialize(ConnectionEnvelope envelope)
    {
        return JsonSerializer.Serialize(envelope, JsonOptions);
    }

    public static byte[] SerializeBytes<TBody>(string type, string sourceDeviceId, TBody body, string? targetDeviceId = null, string? replyTo = null, string? envelopeId = null)
    {
        AutomatonDebug.Log($"ConnectionMessageSerializer.SerializeBytes: Entry - type={type}");
        var result = Encoding.UTF8.GetBytes(Serialize(type, sourceDeviceId, body, targetDeviceId, replyTo, envelopeId));
        AutomatonDebug.Log($"ConnectionMessageSerializer.SerializeBytes: Exiting - byteCount={result.Length}");
        return result;
    }

    public static ConnectionEnvelope? DeserializeEnvelope(string json)
    {
        AutomatonDebug.Log("ConnectionMessageSerializer.DeserializeEnvelope: Entry");
        var result = JsonSerializer.Deserialize<ConnectionEnvelope>(json, JsonOptions);
        
        // Verify checksum on receive
        if (result != null && result.Body.ValueKind != JsonValueKind.Undefined && result.Checksum != 0)
        {
            try
            {
                Crc32.Verify(result.Body, result.Checksum);
            }
            catch (InvalidOperationException ex)
            {
                AutomatonDebug.LogError($"[DeserializeEnvelope] Checksum verification failed for envelope {result?.Id}: {ex.Message}");
                throw;
            }
        }
        
        AutomatonDebug.Log($"ConnectionMessageSerializer.DeserializeEnvelope: Exiting - type={result?.Type}, id={result?.Id}");
        return result;
    }

    public static TBody? DeserializeBody<TBody>(ConnectionEnvelope envelope) where TBody : class
    {
        AutomatonDebug.Log($"ConnectionMessageSerializer.DeserializeBody: Entry - envelopeType={envelope?.Type}");
        TBody? result = envelope?.Body.ValueKind == JsonValueKind.Undefined
            ? null
            : envelope?.Body.Deserialize<TBody>(JsonOptions);
        AutomatonDebug.Log("ConnectionMessageSerializer.DeserializeBody: Exiting");
        return result;
    }
}
