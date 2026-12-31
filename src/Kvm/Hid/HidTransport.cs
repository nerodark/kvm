using Kvm.Native;

namespace Kvm.Hid;

public enum HidWriteStatus
{
    Ok,
    WouldBlock,
    Overflow,
    Incomplete,
    Error,
}

public readonly record struct HidWriteResult(HidWriteStatus Status, int Errno = 0, int Written = 0);

/// <summary>Abstraction over /dev/hidgN character devices so report logic can be tested without hardware.</summary>
public interface IHidTransport
{
    /// <summary>Opens the device (O_RDWR | O_NONBLOCK). Throws <see cref="IOException"/> when it cannot be opened.</summary>
    IHidHandle Open(string devicePath);
}

public interface IHidHandle : IDisposable
{
    HidWriteResult Write(ReadOnlySpan<byte> data);
}

/// <summary>libc-based implementation used on the target device.</summary>
public sealed class LinuxHidTransport : IHidTransport
{
    public IHidHandle Open(string devicePath)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(devicePath))
        {
            throw new IOException($"Failed to open HID device {devicePath}");
        }

        var fd = Libc.Open(devicePath, Libc.O_RDWR | Libc.O_NONBLOCK, 0x1B6); // 0666
        if (fd < 0)
        {
            throw new IOException($"Failed to open HID device {devicePath}");
        }

        return new Handle(fd);
    }

    private sealed unsafe class Handle(int fd) : IHidHandle
    {
        private int _fd = fd;

        public HidWriteResult Write(ReadOnlySpan<byte> data)
        {
            nint written;
            fixed (byte* ptr = data)
            {
                written = Libc.Write(_fd, ptr, (nuint)data.Length);
            }

            if (written < 0)
            {
                var errno = Libc.LastErrno;
                return errno switch
                {
                    Libc.EAGAIN => new HidWriteResult(HidWriteStatus.WouldBlock, errno),
                    Libc.EOVERFLOW => new HidWriteResult(HidWriteStatus.Overflow, errno),
                    _ => new HidWriteResult(HidWriteStatus.Error, errno),
                };
            }

            return written == data.Length
                ? new HidWriteResult(HidWriteStatus.Ok, 0, (int)written)
                : new HidWriteResult(HidWriteStatus.Incomplete, 0, (int)written);
        }

        public void Dispose()
        {
            if (_fd >= 0)
            {
                Libc.Close(_fd);
                _fd = -1;
            }
        }
    }
}
