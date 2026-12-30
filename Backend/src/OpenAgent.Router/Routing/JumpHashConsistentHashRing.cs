using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OpenAgent.Contracts.Routing;

namespace OpenAgent.Router.Routing;

/// <summary>
/// Jump consistent hash implementation used for Router session affinity.
/// </summary>
internal sealed class JumpHashConsistentHashRing : IConsistentHashRing
{
    private string[] _nodes = [];

    public string? GetNode(string key)
    {
        string[] nodes = _nodes;
        if (nodes.Length == 0)
        {
            return null;
        }

        ulong hash = ComputeHash(key);
        int bucket = JumpHash(hash, nodes.Length);
        return nodes[bucket];
    }

    public void UpdateNodes(IEnumerable<string> nodeIds)
    {
        _nodes = nodeIds?
            .Where(nodeId => !string.IsNullOrWhiteSpace(nodeId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray() ?? [];
    }

    private static ulong ComputeHash(string key)
    {
        int byteCount = Encoding.UTF8.GetByteCount(key);
        byte[]? rented = null;
        Span<byte> utf8 = byteCount <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            int written = Encoding.UTF8.GetBytes(key.AsSpan(), utf8);
            Span<byte> hash = stackalloc byte[20];
            SHA1.HashData(utf8[..written], hash);
            return BinaryPrimitives.ReadUInt64LittleEndian(hash);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int JumpHash(ulong key, int bucketCount)
    {
        int bucket = -1;
        int next = 0;
        while (next < bucketCount)
        {
            bucket = next;
            key = key * 2862933555777941757UL + 1;
            next = (int)((bucket + 1) * (double)(1L << 31) / ((key >> 33) + 1));
        }

        return bucket;
    }
}
