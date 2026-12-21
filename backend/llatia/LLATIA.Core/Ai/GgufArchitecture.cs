using System.Text;

namespace LLATIA.Core.Ai;

public static class GgufArchitecture
{
    public static string? TryRead(string modelPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
                return null;

            using var stream = File.OpenRead(modelPath);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) != 4 || magic[0] != (byte)'G' || magic[1] != (byte)'G' || magic[2] != (byte)'U' || magic[3] != (byte)'F')
                return null;

            _ = reader.ReadUInt32();
            _ = reader.ReadUInt64();
            var kvCount = reader.ReadUInt64();
            if (kvCount > 4096) return null;

            for (ulong i = 0; i < kvCount; i++)
            {
                var key = ReadString(reader);
                var type = reader.ReadUInt32();
                if (key == "general.architecture" && type == 8)
                    return ReadString(reader);
                SkipValue(reader, type);
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string ReadString(BinaryReader reader)
    {
        var length = reader.ReadUInt64();
        if (length > 16 * 1024 * 1024) throw new InvalidDataException("GGUF string is too large.");
        return Encoding.UTF8.GetString(reader.ReadBytes(checked((int)length)));
    }

    private static void SkipValue(BinaryReader reader, uint type)
    {
        switch (type)
        {
            case 0:
            case 1:
            case 7:
                reader.ReadByte();
                return;
            case 2:
            case 3:
                reader.ReadUInt16();
                return;
            case 4:
            case 5:
            case 6:
                reader.ReadUInt32();
                return;
            case 10:
            case 11:
            case 12:
                reader.ReadUInt64();
                return;
            case 8:
                _ = ReadString(reader);
                return;
            case 9:
                var elementType = reader.ReadUInt32();
                var count = reader.ReadUInt64();
                if (count > 50_000_000) throw new InvalidDataException("GGUF array is too large.");
                for (ulong i = 0; i < count; i++)
                    SkipValue(reader, elementType);
                return;
            default:
                throw new InvalidDataException("Unsupported GGUF value type.");
        }
    }
}
