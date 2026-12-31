using System.Buffers.Binary;
using System.Text;

namespace Kvm.Audio;

/// <summary>
/// Pure C# Ogg/Opus muxer (RFC 3533 + RFC 7845), replacing the libogg binding of the Crystal version.
/// Each identification/comment header gets its own page as required by RFC 7845, and every audio
/// packet is flushed on its own page to keep streaming latency minimal.
/// </summary>
public sealed class OggOpusMuxer
{
    public const string Vendor = "kvm-dotnet";

    private const int MaxSegmentsPerPage = 255;
    private const byte FlagContinued = 0x01;
    private const byte FlagBos = 0x02;
    private const byte FlagEos = 0x04;

    private static readonly uint[] CrcTable = BuildCrcTable();

    private readonly Stream _output;
    private readonly uint _serial;
    private uint _pageSequence;
    private bool _closed;

    public OggOpusMuxer(Stream output, int serial, int sampleRate, int channels)
    {
        _output = output;
        _serial = unchecked((uint)serial);
        WritePacket(CreateOpusHead(sampleRate, channels), 0, bos: true);
        WritePacket(CreateOpusTags(), 0);
    }

    public uint PagesWritten => _pageSequence;

    public static byte[] CreateOpusHead(int sampleRate, int channels)
    {
        var head = new byte[19];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1; // version
        head[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), 0); // pre-skip
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)sampleRate);
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), 0); // output gain
        head[18] = 0; // channel mapping family
        return head;
    }

    public static byte[] CreateOpusTags()
    {
        var vendor = Encoding.UTF8.GetBytes(Vendor);
        var tags = new byte[8 + 4 + vendor.Length + 4];
        "OpusTags"u8.CopyTo(tags);
        BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(8), (uint)vendor.Length);
        vendor.CopyTo(tags, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(12 + vendor.Length), 0); // no user comments
        return tags;
    }

    /// <summary>Writes an audio packet; <paramref name="granulePosition"/> is the total sample count at its end.</summary>
    public void WritePacket(ReadOnlySpan<byte> packet, long granulePosition) => WritePacket(packet, granulePosition, bos: false);

    /// <summary>Writes an empty end-of-stream page.</summary>
    public void Close(long granulePosition)
    {
        if (_closed)
        {
            return;
        }

        WritePage([], [], granulePosition, FlagEos);
        _closed = true;
    }

    private void WritePacket(ReadOnlySpan<byte> packet, long granulePosition, bool bos)
    {
        if (_closed)
        {
            throw new InvalidOperationException("Stream already closed");
        }

        // Lacing: n/255 segments of 255 plus a terminating segment (< 255, possibly 0).
        var totalSegments = packet.Length / 255 + 1;
        var offset = 0;
        var segmentIndex = 0;
        var first = true;
        while (segmentIndex < totalSegments)
        {
            var count = Math.Min(MaxSegmentsPerPage, totalSegments - segmentIndex);
            var lacing = new byte[count];
            var bodyLength = 0;
            for (var i = 0; i < count; i++)
            {
                var isLast = segmentIndex + i == totalSegments - 1;
                var size = isLast ? packet.Length - offset - bodyLength : 255;
                lacing[i] = (byte)size;
                bodyLength += size;
            }

            var completes = segmentIndex + count == totalSegments;
            byte flags = 0;
            if (bos && first)
            {
                flags |= FlagBos;
            }

            if (!first)
            {
                flags |= FlagContinued;
            }

            WritePage(lacing, packet.Slice(offset, bodyLength), completes ? granulePosition : -1, flags);
            offset += bodyLength;
            segmentIndex += count;
            first = false;
        }
    }

    private void WritePage(ReadOnlySpan<byte> lacing, ReadOnlySpan<byte> body, long granulePosition, byte flags)
    {
        var page = new byte[27 + lacing.Length + body.Length];
        "OggS"u8.CopyTo(page);
        page[4] = 0; // stream structure version
        page[5] = flags;
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granulePosition);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), _serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), _pageSequence++);
        // CRC field (22..25) stays zero while computing the checksum.
        page[26] = (byte)lacing.Length;
        lacing.CopyTo(page.AsSpan(27));
        body.CopyTo(page.AsSpan(27 + lacing.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), Crc(page));
        _output.Write(page);
        _output.Flush();
    }

    /// <summary>Ogg CRC-32: polynomial 0x04C11DB7, initial value 0, no reflection, no final XOR.</summary>
    public static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (var b in data)
        {
            crc = (crc << 8) ^ CrcTable[((crc >> 24) ^ b) & 0xFF];
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var r = i << 24;
            for (var j = 0; j < 8; j++)
            {
                r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
            }

            table[i] = r;
        }

        return table;
    }
}
