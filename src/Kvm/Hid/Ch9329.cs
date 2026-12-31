using Kvm.Infrastructure;
using Kvm.Native;
using Microsoft.Extensions.Logging;

namespace Kvm.Hid;

/// <summary>Byte sink for a serial device; abstracted so the CH9329 protocol can be tested without hardware.</summary>
public interface ISerialPort : IDisposable
{
    void Write(ReadOnlySpan<byte> data);
}

/// <summary>Raw tty access through libc (configured beforehand with stty).</summary>
public sealed unsafe class LinuxSerialPort : ISerialPort
{
    private const int ONoCtty = 0x100; // Same value on x86_64 and aarch64
    private int _fd;

    public LinuxSerialPort(string device)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new IOException($"Failed to open {device}: serial devices require Linux");
        }

        _fd = Libc.Open(device, Libc.O_RDWR | ONoCtty, 0);
        if (_fd < 0)
        {
            throw new IOException($"Failed to open {device}: {Libc.ErrnoMessage(Libc.LastErrno)}");
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* ptr = data)
        {
            var offset = 0;
            while (offset < data.Length)
            {
                var written = Libc.Write(_fd, ptr + offset, (nuint)(data.Length - offset));
                if (written < 0)
                {
                    throw new IOException($"Serial write failed: {Libc.ErrnoMessage(Libc.LastErrno)}");
                }

                offset += (int)written;
            }
        }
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

/// <summary>
/// WCH CH9329 UART-to-USB-HID bridge (port of ch9329.cr). Protocol mode frames are
/// <c>57 AB ADDR CMD LEN DATA... CHECKSUM</c>, the checksum being the low byte of the sum of all preceding bytes.
/// </summary>
public sealed class Ch9329 : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("CH9329");

    public const byte Header0 = 0x57;
    public const byte Header1 = 0xAB;
    public const byte Address = 0x00;
    public const byte CmdKeyboard = 0x02;
    public const byte CmdMouseAbsolute = 0x04;
    public const byte CmdMouseRelative = 0x05;

    public static readonly int[] SupportedBaudRates = [1200, 2400, 4800, 9600, 14400, 19200, 38400, 57600, 115200];

    private readonly Lock _lock = new();
    private readonly ISerialPort _serial;
    private bool _closed;

    public Ch9329(string device, ISerialPort serial)
    {
        Device = device;
        _serial = serial;
    }

    public string Device { get; }

    /// <summary>Configures the tty as &lt;baud&gt; 8N1 raw with stty and opens it.</summary>
    public static Ch9329 Open(string device, int baud = 9600)
    {
        if (!File.Exists(device))
        {
            throw new IOException($"CH9329 device not found: {device}");
        }

        if (!SupportedBaudRates.Contains(baud))
        {
            throw new ArgumentException($"Unsupported CH9329 baud rate: {baud}");
        }

        // Configure the tty directly so an existing ttyUSB configuration cannot leave the bridge unusable.
        var result = Shell.Run("stty", "-F", device, baud.ToString(), "cs8", "-cstopb", "-parenb", "raw", "-echo", "-ixon", "-ixoff", "-crtscts");
        if (!result.Success)
        {
            throw new IOException($"Failed to configure {device} with stty");
        }

        var ch9329 = new Ch9329(device, new LinuxSerialPort(device));
        Log.LogInformation("CH9329 serial HID bridge opened: {Device} @ {Baud} baud", device, baud);
        return ch9329;
    }

    public static byte[] BuildFrame(byte command, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 255)
        {
            throw new ArgumentException("CH9329 payload cannot exceed 255 bytes", nameof(payload));
        }

        var frame = new byte[6 + payload.Length];
        frame[0] = Header0;
        frame[1] = Header1;
        frame[2] = Address;
        frame[3] = command;
        frame[4] = (byte)payload.Length;
        payload.CopyTo(frame.AsSpan(5));
        byte checksum = 0;
        foreach (var b in frame.AsSpan(0, 5 + payload.Length))
        {
            checksum = unchecked((byte)(checksum + b));
        }

        frame[^1] = checksum;
        return frame;
    }

    /// <summary>Sends an 8-byte USB boot keyboard report.</summary>
    public void KeyboardReport(ReadOnlySpan<byte> report)
    {
        if (report.Length != 8)
        {
            throw new ArgumentException("CH9329 keyboard reports must contain exactly 8 bytes", nameof(report));
        }

        SendFrame(CmdKeyboard, report);
    }

    /// <summary>Converts KVM's relative report (buttons, dx, dy, wheel) to CH9329's (0x01, buttons, dx, dy, wheel).</summary>
    public void MouseReport(ReadOnlySpan<byte> report)
    {
        if (report.Length != 4)
        {
            throw new ArgumentException("CH9329 mouse reports must contain exactly 4 bytes", nameof(report));
        }

        SendFrame(CmdMouseRelative, [0x01, report[0], report[1], report[2], report[3]]);
    }

    /// <summary>Converts KVM's absolute report (buttons, x lo/hi, y lo/hi) to CH9329's (0x02, buttons, x lo/hi, y lo/hi, wheel).</summary>
    public void MouseAbsoluteReport(ReadOnlySpan<byte> report)
    {
        if (report.Length != 5)
        {
            throw new ArgumentException("CH9329 absolute mouse reports must contain exactly 5 bytes", nameof(report));
        }

        SendFrame(CmdMouseAbsolute, [0x02, report[0], report[1], report[2], report[3], report[4], 0x00]);
    }

    private void SendFrame(byte command, ReadOnlySpan<byte> payload)
    {
        var frame = BuildFrame(command, payload);
        lock (_lock)
        {
            _serial.Write(frame);
        }

        Log.LogDebug("CH9329 TX: {Frame}", Convert.ToHexString(frame));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            try
            {
                _serial.Dispose();
            }
            catch (Exception ex)
            {
                Log.LogWarning("Failed to close CH9329 {Device}: {Message}", Device, ex.Message);
            }
        }
    }
}
