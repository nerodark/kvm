using System.Runtime.InteropServices;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Video;

/// <summary>
/// Decodes MJPEG frames to planar YCbCr with libturbojpeg (used by the RDP server). Staying in YCbCr skips both
/// chroma upsampling and colour conversion. Not thread-safe.
/// </summary>
public sealed unsafe partial class JpegDecoder : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("JpegDecoder");
    private static int _unavailableLogged;

    private const int FlagFastDct = 2048;
    private const int ErrorCodeWarning = 0;

    private nint _handle;

    [LibraryImport("turbojpeg", EntryPoint = "tjInitDecompress")]
    private static partial nint TjInitDecompress();

    [LibraryImport("turbojpeg", EntryPoint = "tjDestroy")]
    private static partial int TjDestroy(nint handle);

    [LibraryImport("turbojpeg", EntryPoint = "tjGetErrorCode")]
    private static partial int TjGetErrorCode(nint handle);

    [LibraryImport("turbojpeg", EntryPoint = "tjDecompressHeader3")]
    private static partial int TjDecompressHeader3(nint handle, byte* jpegBuf, CULong jpegSize, int* width, int* height, int* subsamp, int* colorspace);

    [LibraryImport("turbojpeg", EntryPoint = "tjDecompressToYUVPlanes")]
    private static partial int TjDecompressToYuvPlanes(nint handle, byte* jpegBuf, CULong jpegSize, byte** dstPlanes, int width, int* strides, int height, int flags);

    /// <summary>False once libturbojpeg turned out to be missing.</summary>
    public bool Available { get; private set; } = true;

    /// <summary>Returns the decoded frame (owned by the caller), or null if it cannot be decoded.</summary>
    public YuvFrame? Decode(byte[] jpeg)
    {
        if (!Available)
        {
            return null;
        }

        YuvFrame? frame = null;
        try
        {
            if (_handle == 0)
            {
                _handle = TjInitDecompress();
                if (_handle == 0)
                {
                    throw new InvalidOperationException("tjInitDecompress failed");
                }
            }

            fixed (byte* source = jpeg)
            {
                int width, height, subsampling, colorspace;
                var size = new CULong((nuint)jpeg.Length);
                if (TjDecompressHeader3(_handle, source, size, &width, &height, &subsampling, &colorspace) != 0 ||
                    ChromaShifts(subsampling) is not { } shifts || width <= 0 || height <= 0)
                {
                    return null;
                }

                frame = YuvFrame.Rent(width, height, shifts.X, shifts.Y);
                int result;
                fixed (byte* y = frame.Y, cb = frame.Cb, cr = frame.Cr)
                {
                    var planes = stackalloc byte*[3] { y, cb, cr };
                    var strides = stackalloc int[3] { frame.Stride, frame.ChromaStride, frame.ChromaStride };
                    result = TjDecompressToYuvPlanes(_handle, source, size, planes, width, strides, height, FlagFastDct);
                }

                // Cheap capture dongles often emit slightly malformed JPEGs: libjpeg only warns and the image is usable.
                if (result != 0 && TjGetErrorCode(_handle) != ErrorCodeWarning)
                {
                    frame.Release();
                    return null;
                }

                if (subsampling == SubsamplingGray)
                {
                    frame.Cb.AsSpan().Fill(128);
                    frame.Cr.AsSpan().Fill(128);
                }

                frame.ReplicateEdges();
                return frame;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            frame?.Release();
            Available = false;
            if (Interlocked.Exchange(ref _unavailableLogged, 1) == 0)
            {
                Log.LogError("libturbojpeg unavailable, RDP clients will not receive video (install libturbojpeg0): {Message}", ex.Message);
            }

            return null;
        }
    }

    private const int SubsamplingGray = 3;

    private static (int X, int Y)? ChromaShifts(int subsampling) => subsampling switch
    {
        0 => (0, 0), // 4:4:4
        1 => (1, 0), // 4:2:2
        2 => (1, 1), // 4:2:0
        SubsamplingGray => (1, 1), // chroma planes are not written by libturbojpeg
        4 => (0, 1), // 4:4:0
        5 => (2, 0), // 4:1:1
        _ => null,
    };

    public void Dispose()
    {
        if (_handle != 0)
        {
            TjDestroy(_handle);
            _handle = 0;
        }
    }
}
