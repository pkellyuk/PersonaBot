using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Automaton.Core.Services;

/// <summary>
/// CRC32 checksum utility for verifying message integrity.
/// </summary>
public static class Crc32
{
    private static readonly uint[] Table = GenerateTable();

    private static uint[] GenerateTable()
    {
        const uint polynomial = 0xEDB88320;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ polynomial : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    /// <summary>
    /// Computes CRC32 checksum for a byte array.
    /// </summary>
    public static uint Compute(byte[] bytes)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in bytes)
        {
            crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
        }
        return crc ^ 0xFFFFFFFF;
    }

    /// <summary>
    /// Computes CRC32 checksum for a string (UTF8 bytes).
    /// </summary>
    public static uint Compute(string str)
    {
        return Compute(Encoding.UTF8.GetBytes(str));
    }

    /// <summary>
    /// Computes CRC32 checksum for a JsonElement (serialized as string).
    /// </summary>
    public static uint Compute(JsonElement element)
    {
        var json = element.GetRawText();
        return Compute(json);
    }

    /// <summary>
    /// Verifies that the computed checksum matches the expected checksum.
    /// </summary>
    public static void Verify(JsonElement body, uint expectedChecksum)
    {
        var computed = Compute(body);
        if (computed != expectedChecksum)
        {
            throw new InvalidOperationException(
                $"Checksum mismatch: expected={expectedChecksum}, computed={computed}");
        }
    }
}
