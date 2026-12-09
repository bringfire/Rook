using System.Security.Cryptography;
using System.Text;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// RFC 4122 SHA-1 UUIDv5 generator byte-compatible with GraphRoots.GraphDb.Uuid5.
/// </summary>
public static class Uuid5
{
    public static Guid Generate(Guid namespaceId, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Generate(namespaceId, Encoding.UTF8.GetBytes(name));
    }

    public static Guid Generate(Guid namespaceId, ReadOnlySpan<byte> nameBytes)
    {
        Span<byte> namespaceBytes = stackalloc byte[16];
        namespaceId.TryWriteBytes(namespaceBytes);
        SwapByteOrder(namespaceBytes);

        byte[] input = new byte[namespaceBytes.Length + nameBytes.Length];
        namespaceBytes.CopyTo(input);
        nameBytes.CopyTo(input.AsSpan(namespaceBytes.Length));

        byte[] hash = SHA1.HashData(input);
        Span<byte> newGuid = hash.AsSpan(0, 16);

        // Set version (5) and RFC 4122 variant bits.
        newGuid[6] = (byte)((newGuid[6] & 0x0F) | (5 << 4));
        newGuid[8] = (byte)((newGuid[8] & 0x3F) | 0x80);

        SwapByteOrder(newGuid);
        return new Guid(newGuid);
    }

    private static void SwapByteOrder(Span<byte> guid)
    {
        (guid[0], guid[3]) = (guid[3], guid[0]);
        (guid[1], guid[2]) = (guid[2], guid[1]);
        (guid[4], guid[5]) = (guid[5], guid[4]);
        (guid[6], guid[7]) = (guid[7], guid[6]);
    }
}
