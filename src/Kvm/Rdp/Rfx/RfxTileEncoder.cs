using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kvm.Video;

namespace Kvm.Rdp.Rfx;

/// <summary>
/// Encodes 64x64 tiles with RemoteFX (MS-RDPRFX): 5/3 wavelet, quantization, RLGR. Works directly on the YCbCr
/// planes of the JPEG. Subsampled chroma is not upsampled first: with linear interpolation the first-level
/// high-pass coefficients are zero by construction, so that level is skipped (most of the chroma work).
/// Vectorized (NEON / SSE). Not thread-safe: use one instance per worker.
/// </summary>
public sealed class RfxTileEncoder
{
    private const int Size = YuvFrame.TileSize;
    private const int Coefficients = Size * Size;

    /// <summary>Upper bound of the encoded size of one component.</summary>
    public const int MaxComponentLength = 24 * 1024;

    private readonly short[] _buffer = new short[Coefficients];
    private readonly short[] _temp = new short[Coefficients];

    /// <summary>Encodes a tile and returns the lengths of its Y, Cb and Cr data, written one after the other.</summary>
    public (int Y, int Cb, int Cr) Encode(YuvFrame frame, int column, int row, RfxQuantization quantization, bool rlgr1, Span<byte> output)
    {
        LoadFull(frame.Y.AsSpan(row * Size * frame.Stride + column * Size), frame.Stride);
        Forward(_buffer, 32);
        var y = Finish(quantization, rlgr1, output);
        var cb = EncodeChroma(frame, frame.Cb, column, row, quantization, rlgr1, output[y..]);
        var cr = EncodeChroma(frame, frame.Cr, column, row, quantization, rlgr1, output[(y + cb)..]);
        return (y, cb, cr);
    }

    private int EncodeChroma(YuvFrame frame, byte[] plane, int column, int row, RfxQuantization quantization, bool rlgr1, Span<byte> output)
    {
        var stride = frame.ChromaStride;
        var width = Size >> frame.ChromaShiftX;
        var height = Size >> frame.ChromaShiftY;
        var source = plane.AsSpan(row * height * stride + column * width);
        switch (frame.ChromaShiftX, frame.ChromaShiftY)
        {
            case (0, 0):
                LoadFull(source, stride);
                Forward(_buffer, 32);
                break;
            case (1, 1):
                // 4:2:0: the plane is the LL1 band; HL1, LH1 and HH1 are zero.
                _buffer.AsSpan(0, 3072).Clear();
                for (var line = 0; line < 32; line++)
                {
                    Widen(source.Slice(line * stride, 32), _buffer.AsSpan(3072 + line * 32, 32));
                }

                break;
            case (1, 0):
                // 4:2:2: only the vertical pass is needed, giving LL1 and LH1; HL1 and HH1 are zero.
                for (var line = 0; line < Size; line++)
                {
                    Widen(source.Slice(line * stride, 32), _temp.AsSpan(line * 32, 32));
                }

                _buffer.AsSpan(0, 1024).Clear();
                _buffer.AsSpan(2048, 1024).Clear();
                Vertical(_temp, _buffer.AsSpan(3072, 1024), _buffer.AsSpan(1024, 1024), 32, 32);
                break;
            default:
                // Unusual subsamplings: plain upsampling.
                for (var line = 0; line < Size; line++)
                {
                    var samples = source.Slice((line >> frame.ChromaShiftY) * stride, width);
                    for (var x = 0; x < Size; x++)
                    {
                        _buffer[line * Size + x] = (short)((samples[x >> frame.ChromaShiftX] - 128) << 5);
                    }
                }

                Forward(_buffer, 32);
                break;
        }

        return Finish(quantization, rlgr1, output);
    }

    private void LoadFull(ReadOnlySpan<byte> source, int stride)
    {
        for (var line = 0; line < Size; line++)
        {
            Widen(source.Slice(line * stride, Size), _buffer.AsSpan(line * Size, Size));
        }
    }

    /// <summary>Level shift and conversion to the 11.5 fixed point used by RemoteFX.</summary>
    private static void Widen(ReadOnlySpan<byte> source, Span<short> destination)
    {
        ref var input = ref MemoryMarshal.GetReference(source);
        ref var output = ref MemoryMarshal.GetReference(destination);
        var offset = Vector128.Create((short)128);
        for (nuint i = 0; i + 16 <= (nuint)source.Length; i += 16)
        {
            var (low, high) = Vector128.Widen(Vector128.LoadUnsafe(ref input, i));
            ((low.AsInt16() - offset) << 5).StoreUnsafe(ref output, i);
            ((high.AsInt16() - offset) << 5).StoreUnsafe(ref output, i + 8);
        }
    }

    /// <summary>Remaining wavelet levels, quantization and entropy coding of the component in the buffer.</summary>
    private int Finish(RfxQuantization quantization, bool rlgr1, Span<byte> output)
    {
        Forward(_buffer.AsSpan(3072, 1024), 16);
        Forward(_buffer.AsSpan(3840, 256), 8);

        var start = 0;
        var shifts = quantization.Shifts;
        for (var band = 0; band < shifts.Length; band++)
        {
            var length = band < 3 ? 1024 : band < 6 ? 256 : 64;
            Quantize(_buffer.AsSpan(start, length), shifts[band]);
            start += length;
        }

        // The LL3 band is delta-encoded.
        for (var i = Coefficients - 1; i > Coefficients - 64; i--)
        {
            _buffer[i] -= _buffer[i - 1];
        }

        return RlgrEncoder.Encode(_buffer, output, rlgr1);
    }

    private static void Quantize(Span<short> band, int shift)
    {
        ref var origin = ref MemoryMarshal.GetReference(band);
        var rounding = Vector128.Create((short)(1 << (shift - 1)));
        for (nuint i = 0; i < (nuint)band.Length; i += 8)
        {
            ((Vector128.LoadUnsafe(ref origin, i) + rounding) >> shift).StoreUnsafe(ref origin, i);
        }
    }

    /// <summary>One 2D wavelet level, in place: a (2n x 2n) block becomes the HL, LH, HH and LL sub-bands (n x n each).</summary>
    private void Forward(Span<short> block, int half)
    {
        var size = half * 2;
        var area = half * half;
        var low = _temp.AsSpan(0, area * 2);
        var high = _temp.AsSpan(area * 2, area * 2);
        Vertical(block, low, high, size, half);
        for (var line = 0; line < half; line++)
        {
            Horizontal(low.Slice(line * size, size), block.Slice(area * 3 + line * half, half), block.Slice(line * half, half));
            Horizontal(high.Slice(line * size, size), block.Slice(area + line * half, half), block.Slice(area * 2 + line * half, half));
        }
    }

    /// <summary>Vertical 5/3 lifting of 2 * <paramref name="half"/> rows of <paramref name="width"/> columns.</summary>
    private static void Vertical(ReadOnlySpan<short> source, Span<short> low, Span<short> high, int width, int half)
    {
        for (var n = 0; n < half; n++)
        {
            ref var even = ref MemoryMarshal.GetReference(source.Slice(2 * n * width, width));
            ref var odd = ref MemoryMarshal.GetReference(source.Slice((2 * n + 1) * width, width));
            ref var next = ref MemoryMarshal.GetReference(source.Slice(n < half - 1 ? (2 * n + 2) * width : 2 * n * width, width));
            ref var highRow = ref MemoryMarshal.GetReference(high.Slice(n * width, width));
            ref var previousHigh = ref MemoryMarshal.GetReference(high.Slice(n == 0 ? 0 : (n - 1) * width, width));
            ref var lowRow = ref MemoryMarshal.GetReference(low.Slice(n * width, width));
            for (nuint x = 0; x < (nuint)width; x += 8)
            {
                var e = Vector128.LoadUnsafe(ref even, x);
                var h = (Vector128.LoadUnsafe(ref odd, x) - ((e + Vector128.LoadUnsafe(ref next, x)) >> 1)) >> 1;
                h.StoreUnsafe(ref highRow, x);
                // For the first row previousHigh is the row just stored, and (h + h) >> 1 == h as the format requires.
                (e + ((Vector128.LoadUnsafe(ref previousHigh, x) + h) >> 1)).StoreUnsafe(ref lowRow, x);
            }
        }
    }

    /// <summary>Horizontal 5/3 lifting of one row.</summary>
    private static void Horizontal(ReadOnlySpan<short> source, Span<short> low, Span<short> high)
    {
        var half = low.Length;
        ref var input = ref MemoryMarshal.GetReference(source);
        Span<short> evens = stackalloc short[half + 8];
        Span<short> highs = stackalloc short[half + 8];
        ref var even = ref MemoryMarshal.GetReference(evens);
        ref var paddedHigh = ref MemoryMarshal.GetReference(highs);
        ref var highRow = ref MemoryMarshal.GetReference(high);
        ref var lowRow = ref MemoryMarshal.GetReference(low);

        for (nuint n = 0; n < (nuint)half; n += 8)
        {
            Vector128.Narrow(Vector128.LoadUnsafe(ref input, 2 * n).AsInt32(), Vector128.LoadUnsafe(ref input, 2 * n + 8).AsInt32())
                .StoreUnsafe(ref even, n);
        }

        evens[half] = evens[half - 1];

        for (nuint n = 0; n < (nuint)half; n += 8)
        {
            var odd = Vector128.Narrow(
                Vector128.LoadUnsafe(ref input, 2 * n).AsInt32() >>> 16,
                Vector128.LoadUnsafe(ref input, 2 * n + 8).AsInt32() >>> 16);
            var h = (odd - ((Vector128.LoadUnsafe(ref even, n) + Vector128.LoadUnsafe(ref even, n + 1)) >> 1)) >> 1;
            h.StoreUnsafe(ref highRow, n);
            h.StoreUnsafe(ref paddedHigh, n + 1); // shifted by one: paddedHigh[n] is the previous high-pass value
        }

        highs[0] = highs[1];
        for (nuint n = 0; n < (nuint)half; n += 8)
        {
            var sum = Vector128.LoadUnsafe(ref paddedHigh, n) + Vector128.LoadUnsafe(ref paddedHigh, n + 1);
            (Vector128.LoadUnsafe(ref even, n) + (sum >> 1)).StoreUnsafe(ref lowRow, n);
        }
    }
}
