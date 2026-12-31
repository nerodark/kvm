using Kvm.Rdp.Rfx;
using Kvm.Video;

namespace Kvm.Rdp;

/// <summary>Turns the tiles selected for one frame into complete RDP output PDUs.</summary>
public interface IRdpVideoEncoder
{
    string Name { get; }

    /// <summary>
    /// Appends the PDUs to <paramref name="output"/>, and the end offset of each group of PDUs that must be sent
    /// contiguously to <paramref name="boundaries"/> (audio may be interleaved between groups).
    /// </summary>
    void Encode(YuvFrame frame, IReadOnlyList<TileUpdate> tiles, ByteWriter output, List<int> boundaries);
}

/// <summary>RemoteFX over fast-path surface commands; tiles are encoded in parallel.</summary>
public sealed class RfxVideoEncoder(int width, int height, ClientRfx codec, int surfaceBitsCommand, int maxUpdateSize) : IRdpVideoEncoder
{
    /// <summary>Largest fast-path PDU clients are guaranteed to accept (a 14-bit length).</summary>
    private const int MaxFragmentPayload = 0x3FFF - 6;

    /// <summary>Larger updates are split, so that audio does not have to wait for a full-screen refresh.</summary>
    private const int PreferredUpdateSize = 128 * 1024;

    /// <summary>Upper bound of the headers of a surface bits command and of the RemoteFX message in it.</summary>
    private const int CommandOverhead = 192;

    /// <summary>Header of a TS_RFX_TILE.</summary>
    private const int TileOverhead = 19;

    private const int MaxTileLength = 3 * RfxTileEncoder.MaxComponentLength;

    private readonly bool _rlgr1 = codec.Rlgr1;
    private readonly int _maxUpdate = Math.Min(maxUpdateSize, PreferredUpdateSize);
    private readonly Worker[] _workers = CreateWorkers(Math.Clamp(Environment.ProcessorCount, 1, 8));
    private readonly ByteWriter _update = new(PreferredUpdateSize);
    private EncodedTile[] _encoded = [];
    private readonly List<TileRectangle> _rectangles = [];
    private readonly List<int> _rectangleTiles = [];
    private IReadOnlyList<TileUpdate> _tiles = [];
    private int[] _tileAt = [];
    private uint _rfxFrame;
    private bool _headersSent;

    /// <summary>A rectangle of tiles; First is the position of its first tile in _rectangleTiles.</summary>
    private readonly record struct TileRectangle(int Column, int Row, int Width, int Height, int First, int Bytes);

    private readonly record struct EncodedTile(int Worker, int Offset, int Y, int Cb, int Cr)
    {
        public int Length => Y + Cb + Cr;
    }

    private sealed class Worker
    {
        private byte[] _output = new byte[256 * 1024];

        public RfxTileEncoder Encoder { get; } = new();

        public int Position { get; set; }

        public ReadOnlySpan<byte> Data(int offset, int length) => _output.AsSpan(offset, length);

        public Span<byte> Reserve()
        {
            if (_output.Length - Position < MaxTileLength)
            {
                Array.Resize(ref _output, _output.Length * 2);
            }

            return _output.AsSpan(Position);
        }
    }

    public string Name => _rlgr1 ? "RemoteFX (RLGR1)" : "RemoteFX (RLGR3)";

    private static Worker[] CreateWorkers(int count)
    {
        var workers = new Worker[count];
        for (var i = 0; i < count; i++)
        {
            workers[i] = new Worker();
        }

        return workers;
    }

    public void Encode(YuvFrame frame, IReadOnlyList<TileUpdate> tiles, ByteWriter output, List<int> boundaries)
    {
        EncodeTiles(frame, tiles);
        FindRectangles(frame, tiles);

        _update.Clear();
        foreach (var rectangle in _rectangles)
        {
            if (_update.Length > 0 && _update.Length + CommandOverhead + rectangle.Bytes > _maxUpdate)
            {
                Flush(output, boundaries);
            }

            WriteSurfaceBits(rectangle);
        }

        Flush(output, boundaries);
    }

    private void Flush(ByteWriter output, List<int> boundaries)
    {
        if (_update.Length > 0)
        {
            WriteFragments(_update.Span, output);
            _update.Clear();
            boundaries.Add(output.Length);
        }
    }

    /// <summary>
    /// Groups the tiles into rectangles. Each one is sent as a separate image, because clients treat everything that
    /// is inside the destination rectangle but not covered by a tile as undefined.
    /// </summary>
    private void FindRectangles(YuvFrame frame, IReadOnlyList<TileUpdate> tiles)
    {
        var columns = frame.TileColumns;
        var rows = frame.TileRows;
        if (_tileAt.Length != columns * rows)
        {
            _tileAt = new int[columns * rows];
        }

        Array.Fill(_tileAt, -1);
        for (var i = 0; i < tiles.Count; i++)
        {
            _tileAt[tiles[i].Row * columns + tiles[i].Column] = i;
        }

        _rectangles.Clear();
        _rectangleTiles.Clear();
        var budget = _maxUpdate - CommandOverhead - 32;
        for (var position = 0; position < _tileAt.Length; position++)
        {
            if (_tileAt[position] < 0)
            {
                continue;
            }

            var row = position / columns;
            var bytes = 0;
            var width = 0;
            for (var column = position % columns; column < columns && _tileAt[row * columns + column] is >= 0 and var index; column++)
            {
                var size = TileOverhead + _encoded[index].Length;
                if (width > 0 && bytes + size > budget)
                {
                    break;
                }

                bytes += size;
                width++;
            }

            var height = 1;
            while (row + height < rows)
            {
                var rowBytes = 0;
                foreach (var index in _tileAt.AsSpan(position + height * columns, width))
                {
                    rowBytes = index < 0 ? int.MaxValue / 2 : rowBytes + TileOverhead + _encoded[index].Length;
                    if (index < 0)
                    {
                        break;
                    }
                }

                if (bytes + rowBytes > budget)
                {
                    break;
                }

                bytes += rowBytes;
                height++;
            }

            var first = _rectangleTiles.Count;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    ref var index = ref _tileAt[position + y * columns + x];
                    _rectangleTiles.Add(index);
                    index = -1;
                }
            }

            _rectangles.Add(new TileRectangle(position % columns, row, width, height, first, bytes));
        }

        _tiles = tiles;
    }

    private void EncodeTiles(YuvFrame frame, IReadOnlyList<TileUpdate> tiles)
    {
        if (_encoded.Length < tiles.Count)
        {
            _encoded = new EncodedTile[tiles.Count];
        }

        foreach (var worker in _workers)
        {
            worker.Position = 0;
        }

        var next = -1;
        void Run(int workerIndex)
        {
            var worker = _workers[workerIndex];
            int index;
            while ((index = Interlocked.Increment(ref next)) < tiles.Count)
            {
                var tile = tiles[index];
                var buffer = worker.Reserve();
                var (y, cb, cr) = worker.Encoder.Encode(frame, tile.Column, tile.Row, RfxQuantization.All[(int)tile.Quality], _rlgr1, buffer);
                _encoded[index] = new EncodedTile(workerIndex, worker.Position, y, cb, cr);
                worker.Position += y + cb + cr;
            }
        }

        var workers = Math.Min(_workers.Length, (tiles.Count + 3) / 4);
        if (workers <= 1)
        {
            Run(0);
        }
        else
        {
            Parallel.For(0, workers, Run);
        }
    }

    private void WriteSurfaceBits(TileRectangle rectangle)
    {
        var left = rectangle.Column * YuvFrame.TileSize;
        var top = rectangle.Row * YuvFrame.TileSize;
        var right = Math.Min(left + rectangle.Width * YuvFrame.TileSize, width);
        var bottom = Math.Min(top + rectangle.Height * YuvFrame.TileSize, height);
        _update.U16(surfaceBitsCommand).U16(left).U16(top).U16(right).U16(bottom);
        _update.U8(32).U8(0).U8(0).U8(codec.CodecId).U16(right - left).U16(bottom - top); // TS_BITMAP_DATA_EX
        var lengthOffset = _update.Length;
        _update.U32(0);
        WriteRfxMessage(rectangle, right - left, bottom - top);
        _update.PatchU32(lengthOffset, (uint)(_update.Length - lengthOffset - 4));
    }

    private void WriteRfxMessage(TileRectangle rectangle, int imageWidth, int imageHeight)
    {
        var rfxMode = codec.ImageMode ? 2 : 0; // CODEC_MODE
        var entropy = _rlgr1 ? 1 : 4;
        var w = _update;
        if (codec.ImageMode || !_headersSent)
        {
            _headersSent = true;
            w.U16(0xCCC0).U32(12).U32(0xCACCACCA).U16(0x0100); // TS_RFX_SYNC
            w.U16(0xCCC1).U32(10).U8(1).U8(1).U16(0x0100); // TS_RFX_CODEC_VERSIONS
            // TS_RFX_CHANNELS: always the desktop size, as mstsc ignores the images whose channel size differs from the first one.
            w.U16(0xCCC2).U32(12).U8(1).U8(0).U16(width).U16(height);
            w.U16(0xCCC3).U32(13).U8(1).U8(0xFF).U8(0).U16(YuvFrame.TileSize) // TS_RFX_CONTEXT
                .U16(rfxMode | (1 << 3) | (1 << 5) | (entropy << 9) | (1 << 13));
        }

        w.U16(0xCCC4).U32(14).U8(1).U8(0).U32(_rfxFrame++).U16(1); // TS_RFX_FRAME_BEGIN

        w.U16(0xCCC6).U32(23).U8(1).U8(0).U8(1).U16(1) // TS_RFX_REGION
            .U16(0).U16(0).U16(imageWidth).U16(imageHeight).U16(0xCAC1).U16(1);

        var tileSetOffset = w.Length;
        w.U16(0xCCC7).U32(0).U8(1).U8(0).U16(0xCAC2).U16(0); // TS_RFX_TILESET
        w.U16(1 | (rfxMode << 1) | (1 << 4) | (1 << 6) | (entropy << 10) | (1 << 14));
        w.U8(RfxQuantization.All.Length).U8(YuvFrame.TileSize).U16(rectangle.Width * rectangle.Height);
        var tilesSizeOffset = w.Length;
        w.U32(0);
        foreach (var quantization in RfxQuantization.All)
        {
            w.Bytes(quantization.Packed);
        }

        var tilesOffset = w.Length;
        for (var i = 0; i < rectangle.Width * rectangle.Height; i++)
        {
            var index = _rectangleTiles[rectangle.First + i];
            var tile = _tiles[index];
            var encoded = _encoded[index];
            var quality = (int)tile.Quality;
            w.U16(0xCAC3).U32((uint)(19 + encoded.Length)).U8(quality).U8(quality).U8(quality).U16(tile.Column - rectangle.Column).U16(tile.Row - rectangle.Row)
                .U16(encoded.Y).U16(encoded.Cb).U16(encoded.Cr)
                .Bytes(_workers[encoded.Worker].Data(encoded.Offset, encoded.Length));
        }

        w.PatchU32(tilesSizeOffset, (uint)(w.Length - tilesOffset));
        w.PatchU32(tileSetOffset + 2, (uint)(w.Length - tileSetOffset));
        w.U16(0xCCC5).U32(8).U8(1).U8(0); // TS_RFX_FRAME_END
    }

    /// <summary>Splits a surface commands update into fast-path PDUs (MS-RDPBCGR 2.2.9.1.2.1).</summary>
    private static void WriteFragments(ReadOnlySpan<byte> update, ByteWriter output)
    {
        const int surfaceCommands = 0x4, single = 0 << 4, last = 1 << 4, first = 2 << 4, next = 3 << 4;
        for (var offset = 0; offset < update.Length;)
        {
            var length = Math.Min(MaxFragmentPayload, update.Length - offset);
            var isLast = offset + length == update.Length;
            var fragmentation = offset == 0 ? (isLast ? single : first) : isLast ? last : next;
            output.U8(0).U16BE(0x8000 | (length + 6)).U8(surfaceCommands | fragmentation).U16(length).Bytes(update.Slice(offset, length));
            offset += length;
        }
    }
}

/// <summary>Fallback for clients without RemoteFX: lossless planar bitmaps (needs more bandwidth and CPU).</summary>
public sealed class PlanarVideoEncoder(int width, int height, bool fastPath) : IRdpVideoEncoder
{
    private const int Size = YuvFrame.TileSize;
    private const int MaxPayload = 15 * 1024;

    private readonly byte[] _pixels = new byte[Size * Size * 4];
    private readonly ByteWriter _batch = new(MaxPayload + 64);
    private int _rectangles;

    public string Name => "planar bitmaps";

    public void Encode(YuvFrame frame, IReadOnlyList<TileUpdate> tiles, ByteWriter output, List<int> boundaries)
    {
        foreach (var tile in tiles)
        {
            var x = tile.Column * Size;
            var y = tile.Row * Size;
            ToBgrx(frame, x, y);
            Append(x, y, 0, Math.Min(Size, width - x), Math.Min(Size, height - y), output, boundaries);
        }

        Flush(output, boundaries);
    }

    private void Append(int x, int y, int firstRow, int tileWidth, int tileHeight, ByteWriter output, List<int> boundaries)
    {
        var compressed = PlanarCodec.Encode(_pixels, Size * 4, 0, firstRow, tileWidth, tileHeight);
        var length = compressed?.Length ?? tileWidth * tileHeight * 4;
        if (length + 32 > MaxPayload)
        {
            var half = tileHeight / 2;
            Append(x, y, firstRow, tileWidth, half, output, boundaries);
            Append(x, y, firstRow + half, tileWidth, tileHeight - half, output, boundaries);
            return;
        }

        if (_rectangles > 0 && _batch.Length + length + 32 > MaxPayload)
        {
            Flush(output, boundaries);
        }

        if (_rectangles++ == 0)
        {
            _batch.Clear();
            _batch.U16(1).U16(0); // UPDATETYPE_BITMAP, numberRectangles
        }

        var top = y + firstRow;
        _batch.U16(x).U16(top).U16(x + tileWidth - 1).U16(top + tileHeight - 1).U16(tileWidth).U16(tileHeight).U16(32);
        if (compressed is not null)
        {
            _batch.U16(0x0001 | 0x0400).U16(length).Bytes(compressed); // BITMAP_COMPRESSION | NO_BITMAP_COMPRESSION_HDR
            return;
        }

        _batch.U16(0).U16(length);
        for (var row = firstRow + tileHeight - 1; row >= firstRow; row--)
        {
            _batch.Bytes(_pixels.AsSpan(row * Size * 4, tileWidth * 4));
        }
    }

    private void Flush(ByteWriter output, List<int> boundaries)
    {
        if (_rectangles == 0)
        {
            return;
        }

        _batch.PatchU16(2, _rectangles);
        _rectangles = 0;
        if (fastPath)
        {
            output.U8(0).U16BE(0x8000 | (_batch.Length + 6)).U8(0x01).U16(_batch.Length).Bytes(_batch.Span);
        }
        else
        {
            output.Bytes(RdpProtocol.ShareData(RdpProtocol.PduType2Update, _batch.Span));
        }

        boundaries.Add(output.Length);
    }

    private void ToBgrx(YuvFrame frame, int left, int top)
    {
        for (var row = 0; row < Size; row++)
        {
            var luma = frame.Y.AsSpan((top + row) * frame.Stride + left, Size);
            var chromaOffset = ((top + row) >> frame.ChromaShiftY) * frame.ChromaStride + (left >> frame.ChromaShiftX);
            var cbRow = frame.Cb.AsSpan(chromaOffset, Size >> frame.ChromaShiftX);
            var crRow = frame.Cr.AsSpan(chromaOffset, Size >> frame.ChromaShiftX);
            var pixels = _pixels.AsSpan(row * Size * 4, Size * 4);
            for (var x = 0; x < Size; x++)
            {
                // Full-range BT.601 in 16.16 fixed point.
                var y = (luma[x] << 16) + 32768;
                var cb = cbRow[x >> frame.ChromaShiftX] - 128;
                var cr = crRow[x >> frame.ChromaShiftX] - 128;
                pixels[x * 4] = (byte)Math.Clamp((y + 116130 * cb) >> 16, 0, 255);
                pixels[x * 4 + 1] = (byte)Math.Clamp((y - 22554 * cb - 46802 * cr) >> 16, 0, 255);
                pixels[x * 4 + 2] = (byte)Math.Clamp((y + 91881 * cr) >> 16, 0, 255);
                pixels[x * 4 + 3] = 0;
            }
        }
    }
}
