using System.Runtime.InteropServices;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Video;

/// <summary>
/// Re-encodes MJPEG frames at a lower quality using libturbojpeg (replaces the pure-Crystal pluto codec).
/// Decodes to planar YUV and re-encodes from it, avoiding RGB colour conversion on the ARM CPU.
/// Not thread-safe: use one instance per capture thread.
/// </summary>
public sealed unsafe partial class JpegRecoder : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("JpegRecoder");
    private static int _unavailableLogged;

    private const int TjFlagFastDct = 2048;
    private const int YuvPad = 1;

    private nint _decompressor;
    private nint _compressor;
    private byte[] _yuv = [];
    private bool _unavailable;

    [LibraryImport("turbojpeg", EntryPoint = "tjInitDecompress")]
    private static partial nint TjInitDecompress();

    [LibraryImport("turbojpeg", EntryPoint = "tjInitCompress")]
    private static partial nint TjInitCompress();

    [LibraryImport("turbojpeg", EntryPoint = "tjDestroy")]
    private static partial int TjDestroy(nint handle);

    [LibraryImport("turbojpeg", EntryPoint = "tjDecompressHeader3")]
    private static partial int TjDecompressHeader3(nint handle, byte* jpegBuf, CULong jpegSize, int* width, int* height, int* subsamp, int* colorspace);

    [LibraryImport("turbojpeg", EntryPoint = "tjBufSizeYUV2")]
    private static partial CULong TjBufSizeYuv2(int width, int pad, int height, int subsamp);

    [LibraryImport("turbojpeg", EntryPoint = "tjDecompressToYUV2")]
    private static partial int TjDecompressToYuv2(nint handle, byte* jpegBuf, CULong jpegSize, byte* dstBuf, int width, int pad, int height, int flags);

    [LibraryImport("turbojpeg", EntryPoint = "tjCompressFromYUV")]
    private static partial int TjCompressFromYuv(nint handle, byte* srcBuf, int width, int pad, int height, int subsamp, byte** jpegBuf, CULong* jpegSize, int jpegQual, int flags);

    [LibraryImport("turbojpeg", EntryPoint = "tjFree")]
    private static partial void TjFree(byte* buffer);

    /// <summary>Returns the frame re-encoded at <paramref name="quality"/>, or the original frame on any failure.</summary>
    public byte[] Reencode(byte[] frame, int quality)
    {
        if (quality >= 100 || _unavailable)
        {
            return frame;
        }

        try
        {
            if (_decompressor == 0)
            {
                _decompressor = TjInitDecompress();
                _compressor = TjInitCompress();
                if (_decompressor == 0 || _compressor == 0)
                {
                    throw new InvalidOperationException("tjInit failed");
                }
            }

            fixed (byte* src = frame)
            {
                int width, height, subsamp, colorspace;
                if (TjDecompressHeader3(_decompressor, src, new CULong((nuint)frame.Length), &width, &height, &subsamp, &colorspace) != 0)
                {
                    return frame;
                }

                var yuvSize = (int)TjBufSizeYuv2(width, YuvPad, height, subsamp).Value;
                if (_yuv.Length < yuvSize)
                {
                    _yuv = new byte[yuvSize];
                }

                fixed (byte* yuv = _yuv)
                {
                    if (TjDecompressToYuv2(_decompressor, src, new CULong((nuint)frame.Length), yuv, width, YuvPad, height, TjFlagFastDct) != 0)
                    {
                        return frame;
                    }

                    byte* output = null;
                    var outputSize = new CULong(0);
                    try
                    {
                        if (TjCompressFromYuv(_compressor, yuv, width, YuvPad, height, subsamp, &output, &outputSize, quality, TjFlagFastDct) != 0)
                        {
                            return frame;
                        }

                        return new ReadOnlySpan<byte>(output, (int)outputSize.Value).ToArray();
                    }
                    finally
                    {
                        if (output != null)
                        {
                            TjFree(output);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            _unavailable = true;
            if (Interlocked.Exchange(ref _unavailableLogged, 1) == 0)
            {
                Log.LogError("libturbojpeg unavailable, JPEG re-encoding disabled: {Message}", ex.Message);
            }

            return frame;
        }
    }

    public void Dispose()
    {
        if (_decompressor != 0)
        {
            TjDestroy(_decompressor);
            _decompressor = 0;
        }

        if (_compressor != 0)
        {
            TjDestroy(_compressor);
            _compressor = 0;
        }
    }
}
