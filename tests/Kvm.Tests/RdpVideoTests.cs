using Kvm.Rdp;
using Kvm.Rdp.Rfx;
using Kvm.Video;

namespace Kvm.Tests;

public class RdpVideoTests
{
    private static YuvFrame Frame(int width, int height, int shiftX, int shiftY, Func<int, int, byte> luma, Func<int, int, byte>? chroma = null)
    {
        var frame = YuvFrame.Rent(width, height, shiftX, shiftY);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                frame.Y[y * frame.Stride + x] = luma(x, y);
            }
        }

        for (var y = 0; y < (height + (1 << shiftY) - 1) >> shiftY; y++)
        {
            for (var x = 0; x < (width + (1 << shiftX) - 1) >> shiftX; x++)
            {
                var value = chroma?.Invoke(x << shiftX, y << shiftY) ?? 128;
                frame.Cb[y * frame.ChromaStride + x] = value;
                frame.Cr[y * frame.ChromaStride + x] = (byte)(255 - value);
            }
        }

        frame.ReplicateEdges();
        return frame;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RlgrRoundTripsCoefficients(bool rlgr1)
    {
        var random = new Random(42);
        foreach (var density in new[] { 0.0, 0.01, 0.2, 0.9 })
        {
            var data = new short[4096];
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = random.NextDouble() < density ? (short)random.Next(-300, 300) : (short)0;
            }

            data[^1] = 5; // a trailing zero is not exactly representable (see the specification)
            var output = new byte[RfxTileEncoder.MaxComponentLength];
            var length = RlgrEncoder.Encode(data, output, rlgr1);

            Assert.Equal(data, RfxReferenceDecoder.DecodeRlgr(output[..length], data.Length, rlgr1));
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(0, 1)]
    [InlineData(2, 0)]
    public void RfxTileDecodesToTheOriginalPicture(int shiftX, int shiftY)
    {
        var random = new Random(1);
        using var _ = new Releaser(Frame(128, 128, shiftX, shiftY,
            (x, y) => (x / 9 + y / 7) % 2 == 0 ? (byte)235 : (byte)random.Next(10, 40),
            (x, y) => (byte)(60 + x / 2 + y / 3)), out var frame);
        var output = new byte[3 * RfxTileEncoder.MaxComponentLength];
        var lengths = new RfxTileEncoder().Encode(frame, 1, 1, RfxQuantization.Fine, rlgr1: false, output);

        int[] quant = [6, 6, 6, 6, 6, 6, 6, 6, 6, 6];
        var luma = RfxReferenceDecoder.DecodeComponent(output[..lengths.Y], quant, false);
        var cb = RfxReferenceDecoder.DecodeComponent(output[lengths.Y..(lengths.Y + lengths.Cb)], quant, false);
        var cr = RfxReferenceDecoder.DecodeComponent(output[(lengths.Y + lengths.Cb)..(lengths.Y + lengths.Cb + lengths.Cr)], quant, false);
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                Assert.InRange(luma[y * 64 + x] - frame.Y[(64 + y) * frame.Stride + 64 + x], -5, 5);
                var chroma = ((64 + y) >> shiftY) * frame.ChromaStride + ((64 + x) >> shiftX);
                Assert.InRange(cb[y * 64 + x] - frame.Cb[chroma], -5, 5);
                Assert.InRange(cr[y * 64 + x] - frame.Cr[chroma], -5, 5);
            }
        }
    }

    [Fact]
    public void CoarserQuantizationIsSmaller()
    {
        var random = new Random(3);
        using var _ = new Releaser(Frame(64, 64, 1, 1, (_, _) => (byte)random.Next(256)), out var frame);
        var output = new byte[3 * RfxTileEncoder.MaxComponentLength];
        var sizes = RfxQuantization.All.Select(quantization => new RfxTileEncoder().Encode(frame, 0, 0, quantization, false, output).Y).ToArray();

        Assert.True(sizes[0] > sizes[1] && sizes[1] > sizes[2], string.Join(", ", sizes));
    }

    [Fact]
    public void TrackerSendsOnlyWhatChangedThenRefines()
    {
        using var _ = new Releaser(Frame(640, 320, 1, 1, (x, _) => (byte)(x / 4)), out var first);
        using var __ = new Releaser(Frame(640, 320, 1, 1, (x, y) => x == 200 && y == 100 ? (byte)255 : (byte)(x / 4)), out var second);
        var tracker = new TileTracker(first);

        var all = tracker.Select(first, true, TileQuality.Standard, 0).ToList();
        Assert.Equal(50, all.Count);
        Assert.All(all, tile => Assert.Equal(TileQuality.Standard, tile.Quality));
        Assert.True(tracker.RefinementPending);

        // A single pixel is enough, and a small change is sent at full quality.
        Assert.Equal([new TileUpdate(3, 1, TileQuality.Fine)], tracker.Select(second, true, TileQuality.Standard, 10));

        var refined = new List<TileUpdate>();
        for (var now = 1000L; tracker.RefinementPending; now += 50)
        {
            refined.AddRange(tracker.Select(second, false, TileQuality.Standard, now));
        }

        Assert.Equal(49, refined.Distinct().Count());
        Assert.All(refined, tile => Assert.Equal(TileQuality.Fine, tile.Quality));
        Assert.Empty(tracker.Select(second, true, TileQuality.Standard, 5000));

        tracker.Invalidate();
        Assert.Equal(50, tracker.Select(second, false, TileQuality.Standard, 6000).Count);
    }

    [Fact]
    public void TrackerCleansUpCompressionNoiseLater()
    {
        using var _ = new Releaser(Frame(128, 64, 1, 1, (_, _) => 100), out var clean);
        using var __ = new Releaser(Frame(128, 64, 1, 1, (x, _) => x < 64 ? (byte)100 : (byte)104), out var noisy);
        var tracker = new TileTracker(clean);
        tracker.Select(clean, true, TileQuality.Fine, 0);

        Assert.Empty(tracker.Select(noisy, true, TileQuality.Standard, 100));
        Assert.True(tracker.RefinementPending);
        Assert.Equal([new TileUpdate(1, 0, TileQuality.Fine)], tracker.Select(noisy, false, TileQuality.Standard, 2000));
        Assert.False(tracker.RefinementPending);
    }

    [Fact]
    public void RfxUpdatesCoverEachRectangleWithAConstantChannelSize()
    {
        using var _ = new Releaser(Frame(320, 200, 1, 1, (x, y) => (byte)(x ^ y)), out var frame);
        var encoder = new RfxVideoEncoder(320, 200, new ClientRfx(5, false, ImageMode: true), 1, 4_000_000);
        var output = new ByteWriter();
        var boundaries = new List<int>();
        // An L shape (two rectangles) and the bottom-right corner, which is clipped to the desktop.
        TileUpdate[] tiles = [new(0, 0, TileQuality.Fine), new(1, 0, TileQuality.Fine), new(0, 1, TileQuality.Fine), new(4, 3, TileQuality.Fine)];
        encoder.Encode(frame, tiles, output, boundaries);

        Assert.Equal([output.Length], boundaries);
        var commands = SurfaceCommands(output.Span);
        Assert.Equal([(0, 0, 128, 64), (0, 64, 64, 128), (256, 192, 320, 200)], commands.Select(command => command.Rectangle));
        foreach (var (rectangle, data) in commands)
        {
            // TS_RFX_CHANNELS follows the 12-byte sync and the 10-byte codec versions blocks.
            Assert.Equal(0xCCC2, BitConverter.ToUInt16(data, 22));
            Assert.Equal(320, BitConverter.ToUInt16(data, 30));
            Assert.Equal(200, BitConverter.ToUInt16(data, 32));
            Assert.Equal(0xCCC5, BitConverter.ToUInt16(data, data.Length - 8)); // frame end: all the lengths add up
        }
    }

    /// <summary>Reassembles the fast-path fragments and splits the surface commands.</summary>
    internal static List<((int Left, int Top, int Right, int Bottom) Rectangle, byte[] Data)> SurfaceCommands(ReadOnlySpan<byte> pdus)
    {
        var update = new ByteWriter();
        var r = new ByteReader(pdus);
        while (r.Remaining > 0)
        {
            Assert.Equal(0, r.U8());
            var length = r.U16BE() & 0x7FFF;
            Assert.Equal(4, r.U8() & 0x0F);
            Assert.Equal(length - 6, r.U16());
            update.Bytes(r.Bytes(length - 6));
        }

        var commands = new List<((int, int, int, int), byte[])>();
        var u = new ByteReader(update.Span);
        while (u.Remaining > 0)
        {
            Assert.Equal(1, u.U16());
            var rectangle = ((int)u.U16(), (int)u.U16(), (int)u.U16(), (int)u.U16());
            u.Skip(3);
            Assert.Equal(5, u.U8());
            Assert.Equal(rectangle.Item3 - rectangle.Item1, u.U16());
            Assert.Equal(rectangle.Item4 - rectangle.Item2, u.U16());
            commands.Add((rectangle, u.Bytes((int)u.U32()).ToArray()));
        }

        return commands;
    }

    [Fact]
    public void PlanarCodecRoundTrips()
    {
        var random = new Random(5);
        var pixels = new byte[64 * 40 * 4];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = i % 4 == 3 ? (byte)0 : (byte)(i / 256 % 3 == 0 ? random.Next(256) : i / 512);
        }

        var encoded = PlanarCodec.Encode(pixels, 64 * 4, 0, 0, 64, 40);
        Assert.NotNull(encoded);
        Assert.Equal(pixels, PlanarCodec.Decode(encoded, 64, 40));
    }

    [Fact]
    public void PacerLowersTheQualityOnSlowLinksAndRecovers()
    {
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        var pacer = new SendPacer(socket);
        Assert.Equal(TileQuality.Standard, pacer.MotionQuality);
        for (var i = 0; i < 10; i++)
        {
            pacer.Record(120);
        }

        Assert.Equal(TileQuality.Coarse, pacer.MotionQuality);
        for (var i = 0; i < 20; i++)
        {
            pacer.Record(1);
        }

        Assert.Equal(TileQuality.Standard, pacer.MotionQuality);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly YuvFrame _frame;

        public Releaser(YuvFrame frame, out YuvFrame alias) => _frame = alias = frame;

        public void Dispose() => _frame.Release();
    }
}
