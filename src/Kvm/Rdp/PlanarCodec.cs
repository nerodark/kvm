namespace Kvm.Rdp;

/// <summary>
/// RDP 6.0 planar bitmap codec (MS-RDPEGDI 2.2.2.5.1) for 32 bpp bitmaps: no alpha plane, no colour loss,
/// RLE over delta-encoded R, G and B planes. Scanlines are stored bottom-up like other bitmap updates.
/// </summary>
public static class PlanarCodec
{
    private const byte FormatRle = 0x10;
    private const byte FormatNoAlpha = 0x20;

    /// <summary>Encodes a BGRX region (top-down rows with the given stride). Returns null when it would not shrink.</summary>
    public static byte[]? Encode(ReadOnlySpan<byte> bgrx, int stride, int x, int y, int width, int height)
    {
        var output = new ByteWriter(width * height * 3 / 2 + 16);
        output.U8(FormatRle | FormatNoAlpha);
        var plane = new byte[width * height];
        var line = new byte[width];
        var rawSize = width * height * 4;

        // Planes in R, G, B order; BGRX byte offsets 2, 1, 0.
        foreach (var channel in (ReadOnlySpan<int>)[2, 1, 0])
        {
            for (var row = 0; row < height; row++)
            {
                // Bottom-up: plane row 0 is the last source row.
                var src = bgrx.Slice((y + height - 1 - row) * stride + x * 4, width * 4);
                var dst = plane.AsSpan(row * width, width);
                for (var col = 0; col < width; col++)
                {
                    dst[col] = src[col * 4 + channel];
                }
            }

            for (var row = 0; row < height; row++)
            {
                var current = plane.AsSpan(row * width, width);
                if (row == 0)
                {
                    current.CopyTo(line);
                }
                else
                {
                    var previous = plane.AsSpan((row - 1) * width, width);
                    for (var col = 0; col < width; col++)
                    {
                        var delta = (sbyte)(current[col] - previous[col]);
                        line[col] = delta >= 0 ? (byte)(delta << 1) : (byte)((-delta << 1) - 1);
                    }
                }

                EncodeScanline(line.AsSpan(0, width), output);
                if (output.Length >= rawSize)
                {
                    return null;
                }
            }
        }

        return output.ToArray();
    }

    /// <summary>RLE-encodes one scanline into RDP6_RLE_SEGMENTs (a run repeats the last raw byte).</summary>
    internal static void EncodeScanline(ReadOnlySpan<byte> line, ByteWriter output)
    {
        var rawStart = 0;
        var pos = 1;
        while (pos <= line.Length)
        {
            var runLength = 0;
            if (pos < line.Length)
            {
                while (pos + runLength < line.Length && line[pos + runLength] == line[pos - 1])
                {
                    runLength++;
                }
            }

            if (pos == line.Length || runLength >= 3)
            {
                WriteSegments(line[rawStart..pos], runLength, output);
                pos += runLength;
                rawStart = pos;
                if (pos == line.Length)
                {
                    break;
                }

                pos++;
            }
            else
            {
                pos++;
            }
        }
    }

    private static void WriteSegments(ReadOnlySpan<byte> raw, int runLength, ByteWriter output)
    {
        // Raw bytes go in chunks of up to 15; the run (>= 3) is attached to the last chunk.
        while (raw.Length > 15)
        {
            output.U8(15 << 4).Bytes(raw[..15]);
            raw = raw[15..];
        }

        var first = Math.Min(runLength, 15);
        output.U8((raw.Length << 4) | first).Bytes(raw);
        var remaining = runLength - first;
        while (remaining > 0)
        {
            if (remaining >= 32)
            {
                var n = Math.Min(remaining, 47);
                output.U8(((n - 32) << 4) | 2);
                remaining -= n;
            }
            else if (remaining >= 16)
            {
                var n = Math.Min(remaining, 31);
                output.U8(((n - 16) << 4) | 1);
                remaining -= n;
            }
            else if (remaining >= 3)
            {
                output.U8(remaining);
                remaining = 0;
            }
            else
            {
                // 1 or 2 left: nRunLength values 1 and 2 are reserved, so emit them as raw bytes of the run value.
                var value = raw[^1];
                output.U8(remaining << 4);
                for (var i = 0; i < remaining; i++)
                {
                    output.U8(value);
                }

                remaining = 0;
            }
        }
    }

    /// <summary>Reference decoder (mirrors client behaviour); used by tests to validate the encoder.</summary>
    public static byte[] Decode(ReadOnlySpan<byte> data, int width, int height)
    {
        var r = new ByteReader(data);
        var header = r.U8();
        if (header != (FormatRle | FormatNoAlpha))
        {
            throw new RdpProtocolException($"Unsupported planar header 0x{header:x2}");
        }

        var bgrx = new byte[width * height * 4];
        foreach (var channel in (ReadOnlySpan<int>)[2, 1, 0])
        {
            var plane = new byte[width * height];
            for (var row = 0; row < height; row++)
            {
                var decoded = plane.AsSpan(row * width, width);
                var col = 0;
                byte value = 0;
                while (col < width)
                {
                    var control = r.U8();
                    int run = control & 0x0F;
                    int rawCount = control >> 4;
                    if (run == 1)
                    {
                        run = 16 + rawCount;
                        rawCount = 0;
                    }
                    else if (run == 2)
                    {
                        run = 32 + rawCount;
                        rawCount = 0;
                    }

                    for (var i = 0; i < rawCount; i++)
                    {
                        value = r.U8();
                        decoded[col++] = value;
                    }

                    for (var i = 0; i < run; i++)
                    {
                        decoded[col++] = value;
                    }
                }

                if (row > 0)
                {
                    var previous = plane.AsSpan((row - 1) * width, width);
                    for (var c = 0; c < width; c++)
                    {
                        int code = decoded[c];
                        var delta = (code & 1) != 0 ? -((code >> 1) + 1) : code >> 1;
                        decoded[c] = (byte)(previous[c] + delta);
                    }
                }
            }

            for (var row = 0; row < height; row++)
            {
                for (var c = 0; c < width; c++)
                {
                    bgrx[((height - 1 - row) * width + c) * 4 + channel] = plane[row * width + c];
                }
            }
        }

        return bgrx;
    }
}
