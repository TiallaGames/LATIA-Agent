using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Agent.Context;

public sealed record PromptComponentFingerprint(string Stable, string Context)
{
    public static string Compute(IEnumerable<string?> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lengthPrefix = stackalloc byte[sizeof(int)];
        foreach (var component in components)
        {
            var bytes = Encoding.UTF8.GetBytes(component ?? "<null>");
            BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, bytes.Length);
            hash.AppendData(lengthPrefix);
            hash.AppendData(bytes);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
