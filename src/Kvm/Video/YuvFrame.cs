using System.Collections.Concurrent;

namespace Kvm.Video;

/// <summary>
/// A decoded frame as planar full-range YCbCr (the native JPEG representation, also what RemoteFX encodes).
/// Planes are padded to a multiple of 64 luma pixels, with replicated edges, so tiles never need clipping.
/// Reference counted and pooled: a 1080p frame is several MB and would otherwise churn the large object heap.
/// </summary>
public sealed class YuvFrame
{
    public const int TileSize = 64;
    private const int MaxPooled = 6;

    private static readonly ConcurrentQueue<YuvFrame> Pool = new();

    private int _references;

    private YuvFrame(int width, int height, int chromaShiftX, int chromaShiftY)
    {
        Width = width;
        Height = height;
        ChromaShiftX = chromaShiftX;
        ChromaShiftY = chromaShiftY;
        Stride = Align(width);
        PaddedHeight = Align(height);
        ChromaStride = Stride >> chromaShiftX;
        ChromaHeight = PaddedHeight >> chromaShiftY;
        Y = new byte[Stride * PaddedHeight];
        Cb = new byte[ChromaStride * ChromaHeight];
        Cr = new byte[ChromaStride * ChromaHeight];
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>log2 of the horizontal chroma subsampling (1 for 4:2:2 and 4:2:0).</summary>
    public int ChromaShiftX { get; }

    /// <summary>log2 of the vertical chroma subsampling (1 for 4:2:0).</summary>
    public int ChromaShiftY { get; }

    public int Stride { get; }

    public int PaddedHeight { get; }

    public int ChromaStride { get; }

    public int ChromaHeight { get; }

    public byte[] Y { get; }

    public byte[] Cb { get; }

    public byte[] Cr { get; }

    public int TileColumns => Stride / TileSize;

    public int TileRows => PaddedHeight / TileSize;

    /// <summary>Increases with every published frame.</summary>
    public long Sequence { get; set; }

    private static int Align(int value) => (value + TileSize - 1) / TileSize * TileSize;

    public bool SameLayout(YuvFrame other) =>
        Matches(other.Width, other.Height, other.ChromaShiftX, other.ChromaShiftY);

    private bool Matches(int width, int height, int chromaShiftX, int chromaShiftY) =>
        Width == width && Height == height && ChromaShiftX == chromaShiftX && ChromaShiftY == chromaShiftY;

    /// <summary>Returns a frame with undefined content and one reference, reusing a pooled one when possible.</summary>
    public static YuvFrame Rent(int width, int height, int chromaShiftX, int chromaShiftY)
    {
        while (Pool.TryDequeue(out var pooled))
        {
            if (pooled.Matches(width, height, chromaShiftX, chromaShiftY))
            {
                pooled._references = 1;
                return pooled;
            }
            // Different layout (the resolution changed): let the garbage collector take it.
        }

        return new YuvFrame(width, height, chromaShiftX, chromaShiftY) { _references = 1 };
    }

    public YuvFrame AddReference()
    {
        Interlocked.Increment(ref _references);
        return this;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0 && Pool.Count < MaxPooled)
        {
            Pool.Enqueue(this);
        }
    }

    /// <summary>Fills the padding by replicating the last visible column and row of each plane.</summary>
    public void ReplicateEdges()
    {
        Pad(Y, Stride, PaddedHeight, Width, Height);
        var chromaWidth = (Width + (1 << ChromaShiftX) - 1) >> ChromaShiftX;
        var chromaHeight = (Height + (1 << ChromaShiftY) - 1) >> ChromaShiftY;
        Pad(Cb, ChromaStride, ChromaHeight, chromaWidth, chromaHeight);
        Pad(Cr, ChromaStride, ChromaHeight, chromaWidth, chromaHeight);
    }

    private static void Pad(byte[] plane, int stride, int rows, int width, int height)
    {
        if (width < stride)
        {
            for (var row = 0; row < height; row++)
            {
                var line = plane.AsSpan(row * stride, stride);
                line[width..].Fill(line[width - 1]);
            }
        }

        var last = plane.AsSpan((height - 1) * stride, stride);
        for (var row = height; row < rows; row++)
        {
            last.CopyTo(plane.AsSpan(row * stride));
        }
    }
}
