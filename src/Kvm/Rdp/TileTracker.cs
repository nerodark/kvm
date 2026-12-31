using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kvm.Video;

namespace Kvm.Rdp;

/// <summary>Quality at which a tile was last sent, from best to worst (also the RemoteFX quantization index).</summary>
public enum TileQuality : byte
{
    Fine,
    Standard,
    Coarse,
}

public readonly record struct TileUpdate(ushort Column, ushort Row, TileQuality Quality);

/// <summary>
/// Remembers what one client displays and decides which 64x64 tiles to send: those that changed, plus still tiles
/// that were sent in reduced quality or differ by compression noise only, which are refined at a bounded rate.
/// </summary>
public sealed class TileTracker(YuvFrame layout)
{
    /// <summary>Largest per-sample difference attributed to MJPEG noise rather than to a real change.</summary>
    public const int NoiseThreshold = 8;

    /// <summary>How long a tile must be still before it is refined.</summary>
    public const long RefineDelayMs = 250;

    private const int RefineBudget = 24;
    private const int Size = YuvFrame.TileSize;

    private readonly byte[] _y = new byte[layout.Y.Length];
    private readonly byte[] _cb = new byte[layout.Cb.Length];
    private readonly byte[] _cr = new byte[layout.Cr.Length];
    private readonly TileState[] _tiles = new TileState[layout.TileColumns * layout.TileRows];
    private readonly List<TileUpdate> _updates = [];
    private bool _everythingSent;
    private int _refineCursor;

    private struct TileState
    {
        public TileQuality Quality;
        public bool Noise;
        public long SentAt;
    }

    /// <summary>True while some tiles still have to be refined, i.e. Select should be called again even without a new frame.</summary>
    public bool RefinementPending { get; private set; }

    public bool Matches(YuvFrame frame) => layout.SameLayout(frame);

    /// <summary>Forgets what the client displays, so that everything is sent again.</summary>
    public void Invalidate() => _everythingSent = false;

    /// <summary>
    /// Returns the tiles to send for this frame and records them as displayed. <paramref name="isNew"/> is false when
    /// the frame was already processed (refinement only); <paramref name="motionQuality"/> applies to large changes.
    /// </summary>
    public IReadOnlyList<TileUpdate> Select(YuvFrame frame, bool isNew, TileQuality motionQuality, long now)
    {
        _updates.Clear();
        var columns = layout.TileColumns;
        if (isNew || !_everythingSent)
        {
            for (var index = 0; index < _tiles.Length; index++)
            {
                var difference = _everythingSent ? Compare(frame, index % columns, index / columns) : int.MaxValue;
                if (difference > NoiseThreshold)
                {
                    _updates.Add(new TileUpdate((ushort)(index % columns), (ushort)(index / columns), motionQuality));
                }
                else
                {
                    _tiles[index].Noise = difference > 0;
                }
            }

            // A small update (typing, a moving pointer) is cheap enough to be sent at full quality right away.
            if (_updates.Count <= Math.Max(4, _tiles.Length / 16))
            {
                foreach (ref var update in CollectionsMarshal.AsSpan(_updates))
                {
                    update = update with { Quality = TileQuality.Fine };
                }
            }

            _everythingSent = true;
            foreach (var update in _updates)
            {
                MarkSent(frame, update, now);
            }
        }

        Refine(frame, now);
        return _updates;
    }

    private void Refine(YuvFrame frame, long now)
    {
        // While most of the screen moves, bandwidth is better spent on motion.
        var budget = _updates.Count > _tiles.Length / 2 ? 0 : RefineBudget;
        RefinementPending = false;
        var columns = layout.TileColumns;
        var start = _refineCursor;
        for (var step = 0; step < _tiles.Length; step++)
        {
            var index = (start + step) % _tiles.Length;
            ref var tile = ref _tiles[index];
            if (tile is { Quality: TileQuality.Fine, Noise: false })
            {
                continue;
            }

            // Permanently noisy sources (analog converters) are only cleaned up once per second.
            var delay = tile.Quality == TileQuality.Fine ? 1000 : RefineDelayMs;
            if (budget == 0 || now - tile.SentAt < delay)
            {
                RefinementPending = true;
                continue;
            }

            var update = new TileUpdate((ushort)(index % columns), (ushort)(index / columns), TileQuality.Fine);
            _updates.Add(update);
            MarkSent(frame, update, now);
            _refineCursor = index + 1;
            budget--;
        }
    }

    private void MarkSent(YuvFrame frame, TileUpdate update, long now)
    {
        _tiles[update.Row * layout.TileColumns + update.Column] = new TileState { Quality = update.Quality, SentAt = now };
        Copy(frame.Y, _y, layout.Stride, update, Size, Size);
        Copy(frame.Cb, _cb, layout.ChromaStride, update, Size >> layout.ChromaShiftX, Size >> layout.ChromaShiftY);
        Copy(frame.Cr, _cr, layout.ChromaStride, update, Size >> layout.ChromaShiftX, Size >> layout.ChromaShiftY);
    }

    private static void Copy(byte[] source, byte[] destination, int stride, TileUpdate tile, int width, int height)
    {
        var offset = tile.Row * height * stride + tile.Column * width;
        for (var line = 0; line < height; line++, offset += stride)
        {
            source.AsSpan(offset, width).CopyTo(destination.AsSpan(offset));
        }
    }

    private int Compare(YuvFrame frame, int column, int row)
    {
        var luma = MaxDifference(frame.Y, _y, layout.Stride, column, row, Size, Size);
        if (luma > NoiseThreshold)
        {
            return luma;
        }

        var width = Size >> layout.ChromaShiftX;
        var height = Size >> layout.ChromaShiftY;
        var cb = MaxDifference(frame.Cb, _cb, layout.ChromaStride, column, row, width, height);
        return cb > NoiseThreshold
            ? cb
            : Math.Max(Math.Max(luma, cb), MaxDifference(frame.Cr, _cr, layout.ChromaStride, column, row, width, height));
    }

    /// <summary>Largest absolute sample difference in the tile; stops early once it exceeds the noise threshold.</summary>
    private static int MaxDifference(byte[] current, byte[] displayed, int stride, int column, int row, int width, int height)
    {
        var offset = row * height * stride + column * width;
        var threshold = Vector128.Create((byte)NoiseThreshold);
        var maximum = Vector128<byte>.Zero;
        for (var line = 0; line < height; line++, offset += stride)
        {
            ref var a = ref MemoryMarshal.GetReference(current.AsSpan(offset, width));
            ref var b = ref MemoryMarshal.GetReference(displayed.AsSpan(offset, width));
            for (nuint x = 0; x < (nuint)width; x += 16)
            {
                var left = Vector128.LoadUnsafe(ref a, x);
                var right = Vector128.LoadUnsafe(ref b, x);
                maximum = Vector128.Max(maximum, Vector128.Max(left, right) - Vector128.Min(left, right));
            }

            if (Vector128.GreaterThanAny(maximum, threshold))
            {
                return NoiseThreshold + 1;
            }
        }

        return maximum == Vector128<byte>.Zero ? 0 : 1;
    }
}
