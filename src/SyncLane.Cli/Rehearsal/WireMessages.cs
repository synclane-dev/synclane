using System.Buffers.Binary;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// Counts messages of PostgreSQL's wire protocol in one direction of a connection, however the bytes are cut up. It
/// looks at a message's type and length and skips what is in it.
/// </summary>
/// <param name="opensUntyped">Whether the first message has no type, as the one a client opens a connection with.</param>
internal sealed class WireMessages(bool opensUntyped)
{
    private const int Length = 4;

    private readonly byte[] _head = new byte[1 + Length];
    private bool _untyped = opensUntyped;
    private int _read;
    private int _skip;

    /// <summary>How many messages of these types begin in <paramref name="bytes"/>. The untyped one is never counted.</summary>
    public int Count(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> types)
    {
        var count = 0;
        while (!bytes.IsEmpty)
        {
            if (_skip > 0)
            {
                var skipped = Math.Min(_skip, bytes.Length);
                _skip -= skipped;
                bytes = bytes[skipped..];
                continue;
            }

            _head[_read++] = bytes[0];
            bytes = bytes[1..];
            var type = _untyped ? 0 : 1;
            if (_read < type + Length)
                continue;

            // The length counts itself.
            _skip = BinaryPrimitives.ReadInt32BigEndian(_head.AsSpan(type, Length)) - Length;
            _read = 0;
            if (type == 1 && types.Contains(_head[0]))
                count++;

            _untyped = false;
        }

        return count;
    }
}
