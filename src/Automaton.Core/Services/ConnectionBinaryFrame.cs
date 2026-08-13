using System.Text;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// The binary frame layout used on the connection: a JSON envelope immediately
/// followed by a raw payload, sent as a single WebSocket binary message.
///
/// The envelope's own type says what the payload is (screen-view JPEG, director
/// audio, ...) - the framing itself is payload agnostic.
///
/// This lived as a private copy in both SlaveConnectionService and
/// MasterServerService. It is here so there is one definition, and so a client that
/// cannot reference the rest of Core (AndroidHelper) can link just this file.
/// </summary>
public static class ConnectionBinaryFrame
{
    /// <summary>
    /// Builds a frame from an already-serialized envelope and its payload.
    /// </summary>
    public static byte[] Combine(string envelopeJson, byte[] payload)
    {
        AutomatonDebug.Log($"ConnectionBinaryFrame.Combine: Entry - jsonLength={envelopeJson?.Length ?? -1}, payloadLength={payload?.Length ?? -1}");

        if (string.IsNullOrEmpty(envelopeJson))
        {
            AutomatonDebug.LogError("ConnectionBinaryFrame.Combine: envelopeJson is null or empty");
            throw new ArgumentException("Envelope JSON must not be null or empty.", nameof(envelopeJson));
        }

        if (payload == null)
        {
            AutomatonDebug.LogError("ConnectionBinaryFrame.Combine: payload is null");
            throw new ArgumentNullException(nameof(payload));
        }

        var headerBytes = Encoding.UTF8.GetBytes(envelopeJson);
        var combined = new byte[headerBytes.Length + payload.Length];
        Buffer.BlockCopy(headerBytes, 0, combined, 0, headerBytes.Length);
        Buffer.BlockCopy(payload, 0, combined, headerBytes.Length, payload.Length);

        AutomatonDebug.Log($"ConnectionBinaryFrame.Combine: Exiting - totalBytes={combined.Length}, headerBytes={headerBytes.Length}");
        return combined;
    }

    /// <summary>
    /// Splits a received frame into its envelope and payload. Returns false when the
    /// data does not carry a complete JSON header followed by at least one payload byte.
    /// </summary>
    public static bool TrySplit(byte[] data, out ConnectionEnvelope? envelope, out byte[] payload)
    {
        AutomatonDebug.Log($"ConnectionBinaryFrame.TrySplit: Entry - dataLength={data?.Length ?? -1}");

        envelope = null;
        payload = [];

        if (data == null || data.Length == 0)
        {
            AutomatonDebug.LogWarning("ConnectionBinaryFrame.TrySplit: Exiting - data is null or empty");
            return false;
        }

        var jsonLength = FindJsonLength(data);
        if (jsonLength <= 0 || jsonLength >= data.Length)
        {
            AutomatonDebug.LogWarning($"ConnectionBinaryFrame.TrySplit: Exiting - no payload after header, jsonLength={jsonLength}, dataLength={data.Length}");
            return false;
        }

        var json = Encoding.UTF8.GetString(data, 0, jsonLength);
        envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);

        payload = new byte[data.Length - jsonLength];
        Buffer.BlockCopy(data, jsonLength, payload, 0, payload.Length);

        AutomatonDebug.Log($"ConnectionBinaryFrame.TrySplit: Exiting - type={envelope?.Type}, headerBytes={jsonLength}, payloadBytes={payload.Length}");
        return true;
    }

    /// <summary>
    /// Finds where the leading JSON object ends by counting braces outside of strings.
    /// </summary>
    public static int FindJsonLength(byte[] data)
    {
        if (data == null)
        {
            return 0;
        }

        var jsonEnd = -1;
        var braceCount = 0;
        var inString = false;
        var escaped = false;

        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (b == '\\' && !escaped)
            {
                escaped = true;
                continue;
            }

            if (b == '"' && !escaped)
            {
                inString = !inString;
                escaped = false;
                continue;
            }

            if (inString)
            {
                escaped = false;
                continue;
            }

            if (b == '{')
            {
                braceCount++;
                if (jsonEnd == -1)
                {
                    jsonEnd = i;
                }
            }
            else if (b == '}')
            {
                braceCount--;
                if (braceCount == 0)
                {
                    return i + 1;
                }
            }

            escaped = false;
        }

        return jsonEnd > 0 ? jsonEnd : 0;
    }
}
