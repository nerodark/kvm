using System.Buffers.Binary;
using System.Text;
using Kvm.Native;

namespace Kvm.Video;

public sealed class V4l2Exception(string message) : Exception(message);

public sealed record V4l2Capability(string Driver, string Card, string BusInfo, uint Version, uint Capabilities, uint DeviceCaps)
{
    public bool VideoCapture => (Capabilities & V4l2.CapVideoCapture) != 0;
}

public sealed record V4l2FormatDescription(uint Index, string Description, uint PixelFormat, uint Flags)
{
    public string FormatName => V4l2.FormatName(PixelFormat);
}

public sealed record V4l2PixFormat(uint Width, uint Height, uint PixelFormat, uint BytesPerLine, uint SizeImage)
{
    public string FormatName => V4l2.FormatName(PixelFormat);
}

/// <summary>V4L2 constants and ioctl request codes for 64-bit Linux (x86_64 / aarch64).</summary>
public static class V4l2
{
    public const nuint VIDIOC_QUERYCAP = 0x80685600;
    public const nuint VIDIOC_ENUM_FMT = 0xc0405602;
    public const nuint VIDIOC_G_FMT = 0xc0d05604;
    public const nuint VIDIOC_S_FMT = 0xc0d05605;
    public const nuint VIDIOC_REQBUFS = 0xc0145608;
    public const nuint VIDIOC_QUERYBUF = 0xc0585609;
    public const nuint VIDIOC_QBUF = 0xc058560f;
    public const nuint VIDIOC_DQBUF = 0xc0585611;
    public const nuint VIDIOC_STREAMON = 0x40045612;
    public const nuint VIDIOC_STREAMOFF = 0x40045613;
    public const nuint VIDIOC_G_PARM = 0xc0cc5615;
    public const nuint VIDIOC_S_PARM = 0xc0cc5616;
    public const nuint VIDIOC_S_CTRL = 0xc008561c;
    public const nuint VIDIOC_ENUM_FRAMESIZES = 0xc02c564a;

    public const uint CapVideoCapture = 0x00000001;
    public const uint BufTypeVideoCapture = 1;
    public const uint MemoryMmap = 1;
    public const uint FieldAny = 0;
    public const uint FrmSizeTypeDiscrete = 1;
    public const uint FrmSizeTypeContinuous = 2;
    public const uint FrmSizeTypeStepwise = 3;
    public const uint CidJpegCompressionQuality = 0x009d0903;

    public const uint PixFmtMjpg = 0x47504A4D;
    public const uint PixFmtJpeg = 0x4745504A;

    // Struct sizes on LP64.
    public const int SizeCapability = 104;
    public const int SizeFmtDesc = 64;
    public const int SizeFormat = 208;
    public const int SizeRequestBuffers = 20;
    public const int SizeBuffer = 88;
    public const int SizeControl = 8;
    public const int SizeStreamParm = 204;
    public const int SizeFrmSizeEnum = 44;

    private static readonly Dictionary<uint, string> Names = new()
    {
        [0x31424752] = "RGB332",
        [0x36424752] = "RGB565",
        [0x33424752] = "RGB24",
        [0x34424752] = "RGB32",
        [0x56595559] = "YUYV",
        [0x59565955] = "UYVY",
        [0x32315559] = "YUV420",
        [0x50323234] = "YUV422P",
        [PixFmtMjpg] = "MJPG",
        [PixFmtJpeg] = "JPEG",
    };

    public static string FourCc(uint value) => Encoding.ASCII.GetString(BitConverter.IsLittleEndian
        ? BitConverter.GetBytes(value)
        : BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(value)));

    public static string FormatName(uint pixelFormat) => Names.TryGetValue(pixelFormat, out var name) ? name : FourCc(pixelFormat);

    internal static string ReadCString(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }
}

/// <summary>A V4L2 capture device using memory-mapped streaming I/O (port of the v4cr shard).</summary>
public sealed unsafe class V4l2Device(string devicePath) : IDisposable
{
    private readonly List<(nint Ptr, nuint Length)> _buffers = [];
    private int _fd = -1;

    public string DevicePath { get; } = devicePath;

    public bool IsOpen => _fd >= 0;

    public int BufferCount => _buffers.Count;

    public void Open()
    {
        if (IsOpen)
        {
            throw new V4l2Exception("Device already open");
        }

        if (!OperatingSystem.IsLinux())
        {
            throw new V4l2Exception($"Failed to open device: {DevicePath} (V4L2 requires Linux)");
        }

        var fd = Libc.Open(DevicePath, Libc.O_RDWR | Libc.O_NONBLOCK, 0);
        if (fd < 0)
        {
            throw new V4l2Exception($"Failed to open device: {DevicePath}");
        }

        _fd = fd;
    }

    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        UnmapBuffers();
        Libc.Close(_fd);
        _fd = -1;
    }

    public void Dispose() => Close();

    private void EnsureOpen()
    {
        if (!IsOpen)
        {
            throw new V4l2Exception("Device not open");
        }
    }

    private int Ioctl(nuint request, byte* arg) => Libc.Ioctl(_fd, request, arg);

    private V4l2Exception Error(string message)
    {
        var errno = Libc.LastErrno;
        return new V4l2Exception($"{message}: {Libc.ErrnoMessage(errno)} (errno {errno})");
    }

    public V4l2Capability QueryCapability()
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeCapability];
        new Span<byte>(buf, V4l2.SizeCapability).Clear();
        if (Ioctl(V4l2.VIDIOC_QUERYCAP, buf) < 0)
        {
            throw Error("Failed to query capabilities");
        }

        var span = new ReadOnlySpan<byte>(buf, V4l2.SizeCapability);
        return new V4l2Capability(
            V4l2.ReadCString(span[..16]),
            V4l2.ReadCString(span.Slice(16, 32)),
            V4l2.ReadCString(span.Slice(48, 32)),
            BinaryPrimitives.ReadUInt32LittleEndian(span[80..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[84..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[88..]));
    }

    public List<V4l2FormatDescription> SupportedFormats()
    {
        EnsureOpen();
        var formats = new List<V4l2FormatDescription>();
        var buf = stackalloc byte[V4l2.SizeFmtDesc];
        for (uint index = 0; ; index++)
        {
            var span = new Span<byte>(buf, V4l2.SizeFmtDesc);
            span.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(span, index);
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], V4l2.BufTypeVideoCapture);
            if (Ioctl(V4l2.VIDIOC_ENUM_FMT, buf) < 0)
            {
                break;
            }

            formats.Add(new V4l2FormatDescription(
                index,
                V4l2.ReadCString(span.Slice(12, 32)),
                BinaryPrimitives.ReadUInt32LittleEndian(span[44..]),
                BinaryPrimitives.ReadUInt32LittleEndian(span[8..])));
        }

        return formats;
    }

    public List<(uint Width, uint Height)> SupportedResolutions(uint pixelFormat)
    {
        EnsureOpen();
        var result = new List<(uint, uint)>();
        var buf = stackalloc byte[V4l2.SizeFrmSizeEnum];
        for (uint index = 0; ; index++)
        {
            var span = new Span<byte>(buf, V4l2.SizeFrmSizeEnum);
            span.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(span, index);
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], pixelFormat);
            if (Ioctl(V4l2.VIDIOC_ENUM_FRAMESIZES, buf) < 0)
            {
                break;
            }

            var type = BinaryPrimitives.ReadUInt32LittleEndian(span[8..]);
            if (type == V4l2.FrmSizeTypeDiscrete)
            {
                result.Add((BinaryPrimitives.ReadUInt32LittleEndian(span[12..]), BinaryPrimitives.ReadUInt32LittleEndian(span[16..])));
            }
            else if (type is V4l2.FrmSizeTypeStepwise or V4l2.FrmSizeTypeContinuous)
            {
                // stepwise: min_width, max_width, step_width, min_height, max_height, step_height
                result.Add((BinaryPrimitives.ReadUInt32LittleEndian(span[16..]), BinaryPrimitives.ReadUInt32LittleEndian(span[28..])));
            }
        }

        return result;
    }

    public V4l2PixFormat GetFormat()
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeFormat];
        var span = new Span<byte>(buf, V4l2.SizeFormat);
        span.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(span, V4l2.BufTypeVideoCapture);
        if (Ioctl(V4l2.VIDIOC_G_FMT, buf) < 0)
        {
            throw Error("Failed to get format");
        }

        return ReadPixFormat(span);
    }

    private static V4l2PixFormat ReadPixFormat(ReadOnlySpan<byte> span)
    {
        // struct v4l2_format { u32 type; (pad); union fmt (8-byte aligned, at offset 8) }
        var pix = span[8..];
        return new V4l2PixFormat(
            BinaryPrimitives.ReadUInt32LittleEndian(pix),
            BinaryPrimitives.ReadUInt32LittleEndian(pix[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(pix[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(pix[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(pix[20..]));
    }

    public V4l2PixFormat SetFormat(uint width, uint height, uint pixelFormat)
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeFormat];
        var span = new Span<byte>(buf, V4l2.SizeFormat);
        span.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(span, V4l2.BufTypeVideoCapture);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], width);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], height);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], pixelFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..], V4l2.FieldAny);
        if (Ioctl(V4l2.VIDIOC_S_FMT, buf) < 0)
        {
            throw Error("Failed to set format");
        }

        return GetFormat();
    }

    public void SetJpegQuality(int quality)
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeControl];
        var span = new Span<byte>(buf, V4l2.SizeControl);
        BinaryPrimitives.WriteUInt32LittleEndian(span, V4l2.CidJpegCompressionQuality);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], quality);
        if (Ioctl(V4l2.VIDIOC_S_CTRL, buf) < 0)
        {
            throw Error("Failed to set JPEG quality");
        }
    }

    public void SetFramerate(uint fps)
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeStreamParm];
        var span = new Span<byte>(buf, V4l2.SizeStreamParm);
        span.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(span, V4l2.BufTypeVideoCapture);
        if (Ioctl(V4l2.VIDIOC_G_PARM, buf) < 0)
        {
            throw Error("Failed to get stream parameters");
        }

        // parm.capture.timeperframe is at offset 4 (type) + 8 (capability, capturemode)
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], fps);
        if (Ioctl(V4l2.VIDIOC_S_PARM, buf) < 0)
        {
            throw Error("Failed to set framerate");
        }
    }

    public void RequestBuffers(uint count)
    {
        EnsureOpen();
        UnmapBuffers();

        var req = stackalloc byte[V4l2.SizeRequestBuffers];
        var reqSpan = new Span<byte>(req, V4l2.SizeRequestBuffers);
        reqSpan.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(reqSpan, count);
        BinaryPrimitives.WriteUInt32LittleEndian(reqSpan[4..], V4l2.BufTypeVideoCapture);
        BinaryPrimitives.WriteUInt32LittleEndian(reqSpan[8..], V4l2.MemoryMmap);
        if (Ioctl(V4l2.VIDIOC_REQBUFS, req) < 0)
        {
            throw Error("Failed to request buffers");
        }

        var granted = BinaryPrimitives.ReadUInt32LittleEndian(reqSpan);
        var buf = stackalloc byte[V4l2.SizeBuffer];
        for (uint i = 0; i < granted; i++)
        {
            var span = InitBuffer(buf, i);
            if (Ioctl(V4l2.VIDIOC_QUERYBUF, buf) < 0)
            {
                throw Error("Failed to query buffer");
            }

            var offset = BinaryPrimitives.ReadUInt32LittleEndian(span[64..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(span[72..]);
            var ptr = Libc.Mmap(0, length, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, _fd, offset);
            if (ptr == Libc.MAP_FAILED)
            {
                throw Error("Failed to mmap buffer");
            }

            _buffers.Add((ptr, length));
        }
    }

    private static Span<byte> InitBuffer(byte* buf, uint index)
    {
        var span = new Span<byte>(buf, V4l2.SizeBuffer);
        span.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(span, index);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], V4l2.BufTypeVideoCapture);
        BinaryPrimitives.WriteUInt32LittleEndian(span[60..], V4l2.MemoryMmap);
        return span;
    }

    public void QueueBuffer(uint index)
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeBuffer];
        InitBuffer(buf, index);
        if (Ioctl(V4l2.VIDIOC_QBUF, buf) < 0)
        {
            throw Error("Failed to queue buffer");
        }
    }

    public void QueueAllBuffers()
    {
        for (uint i = 0; i < _buffers.Count; i++)
        {
            QueueBuffer(i);
        }
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> for a filled buffer and dequeues it.</summary>
    public (uint Index, uint BytesUsed) DequeueBuffer(int timeoutMs = 1000)
    {
        EnsureOpen();
        var buf = stackalloc byte[V4l2.SizeBuffer];
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var span = InitBuffer(buf, 0);
            if (Ioctl(V4l2.VIDIOC_DQBUF, buf) >= 0)
            {
                return (BinaryPrimitives.ReadUInt32LittleEndian(span), BinaryPrimitives.ReadUInt32LittleEndian(span[8..]));
            }

            var errno = Libc.LastErrno;
            var remaining = deadline - Environment.TickCount64;
            if (errno != Libc.EAGAIN || remaining <= 0)
            {
                throw new V4l2Exception(errno == Libc.EAGAIN
                    ? "Failed to dequeue buffer (timeout)"
                    : $"Failed to dequeue buffer: {Libc.ErrnoMessage(errno)} (errno {errno})");
            }

            var pfd = new Libc.PollFd { Fd = _fd, Events = Libc.POLLIN };
            Libc.Poll(&pfd, 1, (int)Math.Min(remaining, int.MaxValue));
        }
    }

    public ReadOnlySpan<byte> BufferData(uint index, uint bytesUsed)
    {
        var (ptr, length) = _buffers[(int)index];
        return new ReadOnlySpan<byte>((void*)ptr, (int)Math.Min(bytesUsed, length));
    }

    public void StartStreaming()
    {
        EnsureOpen();
        var type = V4l2.BufTypeVideoCapture;
        if (Ioctl(V4l2.VIDIOC_STREAMON, (byte*)&type) < 0)
        {
            throw Error("Failed to start streaming");
        }
    }

    public void StopStreaming()
    {
        EnsureOpen();
        var type = V4l2.BufTypeVideoCapture;
        if (Ioctl(V4l2.VIDIOC_STREAMOFF, (byte*)&type) < 0)
        {
            throw Error("Failed to stop streaming");
        }
    }

    private void UnmapBuffers()
    {
        foreach (var (ptr, length) in _buffers)
        {
            Libc.Munmap(ptr, length);
        }

        _buffers.Clear();
    }
}
