using System.Buffers.Binary;
using System.Text;

namespace Kvm.Rdp;

/// <summary>Growable little/big-endian byte writer used to build RDP PDUs.</summary>
public sealed class ByteWriter
{
    private byte[] _buffer;

    public ByteWriter(int capacity = 256) => _buffer = new byte[capacity];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, Length);

    public ReadOnlyMemory<byte> Memory => _buffer.AsMemory(0, Length);

    /// <summary>Restarts from an empty message, keeping the buffer.</summary>
    public void Clear() => Length = 0;

    public byte[] ToArray() => _buffer.AsSpan(0, Length).ToArray();

    private Span<byte> Grow(int count)
    {
        if (Length + count > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + count));
        }

        var span = _buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public ByteWriter U8(int value)
    {
        Grow(1)[0] = (byte)value;
        return this;
    }

    public ByteWriter U16(int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Grow(2), (ushort)value);
        return this;
    }

    public ByteWriter U16BE(int value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(Grow(2), (ushort)value);
        return this;
    }

    public ByteWriter U32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Grow(4), value);
        return this;
    }

    public ByteWriter U64(ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(Grow(8), value);
        return this;
    }

    public ByteWriter Bytes(ReadOnlySpan<byte> data)
    {
        data.CopyTo(Grow(data.Length));
        return this;
    }

    public ByteWriter Zeros(int count)
    {
        Grow(count).Clear();
        return this;
    }

    public ByteWriter Utf16(string text) => Bytes(Encoding.Unicode.GetBytes(text));

    /// <summary>Overwrites a little-endian u16 at <paramref name="offset"/> (for length fields known later).</summary>
    public void PatchU16(int offset, int value) => BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(offset), (ushort)value);

    /// <summary>Overwrites a little-endian u32 at <paramref name="offset"/>.</summary>
    public void PatchU32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(offset), value);
}

/// <summary>Bounds-checked sequential reader; throws <see cref="RdpProtocolException"/> on truncated input.</summary>
public ref struct ByteReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Position { get; set; }

    public readonly int Remaining => _data.Length - Position;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || Position + count > _data.Length)
        {
            throw new RdpProtocolException($"Truncated PDU (need {count} bytes at {Position}, have {_data.Length - Position})");
        }

        var span = _data.Slice(Position, count);
        Position += count;
        return span;
    }

    public byte U8() => Take(1)[0];

    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public ushort U16BE() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));

    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public ReadOnlySpan<byte> Bytes(int count) => Take(count);

    public void Skip(int count) => Take(count);

    public readonly ReadOnlySpan<byte> Rest => _data[Position..];
}

public sealed class RdpProtocolException(string message) : Exception(message);
