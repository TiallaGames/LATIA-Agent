using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LLATIA.Services.Agent;

// Join PCM payloads rather than concatenating independent RIFF containers.
internal static class ReplyWave
{
    public static byte[] Join(IEnumerable<byte[]> clips)
    {
        byte[]? format = null;
        using var pcm = new MemoryStream();
        foreach (var clip in clips)
        {
            if (clip.Length < 12 || Encoding.ASCII.GetString(clip, 0, 4) != "RIFF" || Encoding.ASCII.GetString(clip, 8, 4) != "WAVE")
                throw new IOException("Invalid reply WAV.");
            byte[]? current = null;
            using var data = new MemoryStream();
            for (var offset = 12; offset + 8 <= clip.Length;)
            {
                var length = BitConverter.ToUInt32(clip, offset + 4);
                if (length > int.MaxValue || (long)offset + 8 + length > clip.Length) throw new IOException("Truncated reply WAV.");
                var kind = Encoding.ASCII.GetString(clip, offset, 4);
                if (kind == "fmt ") current = clip.AsSpan(offset + 8, (int)length).ToArray();
                if (kind == "data") data.Write(clip, offset + 8, (int)length);
                offset += 8 + (int)length + ((int)length & 1);
            }
            if (current is null || current.Length < 16 || BitConverter.ToUInt16(current) != 1)
                throw new IOException("Reply voice requires PCM WAV.");
            format ??= current;
            if (!format.SequenceEqual(current)) throw new IOException("Reply voice format changed mid-stream.");
            data.Position = 0;
            data.CopyTo(pcm);
        }
        if (format is null) return [];
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        var pad = format.Length & 1;
        writer.Write("RIFF"u8); writer.Write(checked(20 + format.Length + pad + (int)pcm.Length));
        writer.Write("WAVEfmt "u8); writer.Write(format.Length); writer.Write(format);
        if (pad != 0) writer.Write((byte)0);
        writer.Write("data"u8); writer.Write(checked((int)pcm.Length)); writer.Write(pcm.ToArray());
        return output.ToArray();
    }
}
