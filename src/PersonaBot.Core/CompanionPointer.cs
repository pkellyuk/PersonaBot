using System.Buffers.Binary;

namespace PersonaBot;

// Cursor packets share the framed screen stream with JPEGs. The client opts in before the host sends them.
public readonly record struct CompanionPointer(float X, float Y, float ClickX = 0, float ClickY = 0, int ClickId = 0)
{
    public const string Mode = "ai-pointer-v1";
    private const byte Tag = (byte)'P';
    private const int Size = 21;

    public static bool IsPacket(byte[] data) => data.Length == Size && data[0] == Tag;

    public byte[] Encode()
    {
        var data = new byte[Size];
        data[0] = Tag;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(1), X);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(5), Y);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(9), ClickX);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(13), ClickY);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(17), ClickId);
        return data;
    }

    public static CompanionPointer Decode(byte[] data) => new(
        ReadCoordinate(data.AsSpan(1)), ReadCoordinate(data.AsSpan(5)),
        ReadCoordinate(data.AsSpan(9)), ReadCoordinate(data.AsSpan(13)), BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(17)));

    private static float ReadCoordinate(ReadOnlySpan<byte> value)
    {
        var coordinate = BinaryPrimitives.ReadSingleLittleEndian(value);
        return coordinate is >= 0 and <= 1 ? coordinate : throw new InvalidDataException("Invalid screen pointer coordinates.");
    }
}
