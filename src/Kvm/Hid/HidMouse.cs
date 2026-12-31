using System.Collections.Frozen;
using System.Diagnostics;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Hid;

/// <summary>USB HID mouse emulation, relative and absolute (port of mouse.cr).</summary>
public sealed class HidMouse(IHidTransport transport)
{
    private static readonly ILogger Log = KvmLog.For("HIDMouse");

    public static readonly FrozenDictionary<string, byte> MouseButtons = new Dictionary<string, byte>
    {
        ["left"] = 0x01,
        ["right"] = 0x02,
        ["middle"] = 0x04,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly Lock _rateLock = new();
    private long _lastReportTimestamp;
    private TimeSpan _minReportInterval = TimeSpan.FromMilliseconds(8); // 125 Hz max rate

    public TimeSpan MinReportInterval
    {
        get
        {
            lock (_rateLock)
            {
                return _minReportInterval;
            }
        }
    }

    private static byte ButtonByte(IEnumerable<string> buttons)
    {
        byte value = 0;
        foreach (var button in buttons)
        {
            if (MouseButtons.TryGetValue(button, out var bit))
            {
                value |= bit;
            }
        }

        return value;
    }

    /// <summary>5-byte report: buttons, X (LE 16-bit), Y (LE 16-bit), each clamped to 0..32767.</summary>
    public static byte[] CreateMouseAbsoluteReport(IEnumerable<string>? buttons = null, int x = 0, int y = 0)
    {
        var report = new byte[5];
        report[0] = ButtonByte(buttons ?? []);
        var xc = Math.Clamp(x, 0, 32767);
        var yc = Math.Clamp(y, 0, 32767);
        report[1] = (byte)(xc & 0xFF);
        report[2] = (byte)((xc >> 8) & 0xFF);
        report[3] = (byte)(yc & 0xFF);
        report[4] = (byte)((yc >> 8) & 0xFF);
        return report;
    }

    /// <summary>4-byte relative report: buttons, X, Y, wheel (signed, clamped to -127..127).</summary>
    public static byte[] CreateMouseReport(IEnumerable<string>? buttons = null, int xDelta = 0, int yDelta = 0, int wheel = 0)
    {
        return
        [
            ButtonByte(buttons ?? []),
            unchecked((byte)(sbyte)Math.Clamp(xDelta, -127, 127)),
            unchecked((byte)(sbyte)Math.Clamp(yDelta, -127, 127)),
            unchecked((byte)(sbyte)Math.Clamp(wheel, -127, 127)),
        ];
    }

    public void SendMouseAbsoluteReport(string devicePath, byte[] report)
    {
        using var handle = transport.Open(devicePath);
        Log.LogDebug("Writing absolute mouse report: {Report}", Convert.ToHexString(report));
        var result = handle.Write(report);
        switch (result.Status)
        {
            case HidWriteStatus.Ok:
                Log.LogDebug("Absolute mouse HID write completed successfully");
                break;
            case HidWriteStatus.Incomplete:
                Log.LogError("Absolute mouse report write incomplete: {Written}/{Size} bytes", result.Written, report.Length);
                break;
            default:
                Log.LogError("Absolute mouse report write failed with errno: {Errno}", result.Errno);
                break;
        }
    }

    public void SendMouseAbsoluteMove(string devicePath, int x, int y, IEnumerable<string>? buttons = null)
        => SendMouseAbsoluteReport(devicePath, CreateMouseAbsoluteReport(buttons, x, y));

    public void SendMouseReport(string devicePath, byte[] report)
    {
        TimeSpan sleepTime;
        lock (_rateLock)
        {
            var sinceLast = Stopwatch.GetElapsedTime(_lastReportTimestamp);
            sleepTime = _lastReportTimestamp != 0 && sinceLast < _minReportInterval ? _minReportInterval - sinceLast : TimeSpan.Zero;
        }

        if (sleepTime > TimeSpan.Zero)
        {
            Log.LogDebug("Rate limiting: sleeping {Ms}ms", sleepTime.TotalMilliseconds);
            Thread.Sleep(sleepTime);
        }

        using var handle = transport.Open(devicePath);
        Log.LogDebug("Writing mouse report: {Report}", Convert.ToHexString(report));
        var result = handle.Write(report);
        switch (result.Status)
        {
            case HidWriteStatus.Ok:
                Log.LogDebug("Mouse HID write completed successfully");
                lock (_rateLock)
                {
                    _lastReportTimestamp = Stopwatch.GetTimestamp();
                }

                break;
            case HidWriteStatus.WouldBlock:
                Log.LogWarning("Mouse report write would block - host may not be reading HID reports");
                break;
            case HidWriteStatus.Overflow:
                Log.LogWarning("Mouse report overflow (errno -75) - applying aggressive rate limiting");
                lock (_rateLock)
                {
                    // Double the interval on overflow, clamped to 33..200 ms.
                    var doubled = _minReportInterval * 2.0;
                    _minReportInterval = TimeSpan.FromTicks(Math.Clamp(doubled.Ticks, TimeSpan.FromMilliseconds(33).Ticks, TimeSpan.FromMilliseconds(200).Ticks));
                    Log.LogDebug("Increased minimum report interval to {Ms}ms", _minReportInterval.TotalMilliseconds);
                }

                Thread.Sleep(100);
                break;
            case HidWriteStatus.Incomplete:
                Log.LogError("Mouse report write incomplete: {Written}/{Size} bytes", result.Written, report.Length);
                break;
            default:
                Log.LogError("Mouse report write failed with errno: {Errno}", result.Errno);
                break;
        }
    }

    public void SendMouseClick(string devicePath, string button)
    {
        SendMouseReport(devicePath, CreateMouseReport([button]));
        Thread.Sleep(1);
        SendMouseReport(devicePath, CreateMouseReport());
    }

    public void SendMousePress(string devicePath, string button) => SendMouseReport(devicePath, CreateMouseReport([button]));

    public void SendMouseRelease(string devicePath, string button) => SendMouseReport(devicePath, CreateMouseReport());

    public void SendMouseMoveWithButtons(string devicePath, int xDelta, int yDelta, IEnumerable<string> buttons)
        => SendMouseReport(devicePath, CreateMouseReport(buttons, xDelta, yDelta));

    public void SendMouseWheel(string devicePath, int wheelDelta) => SendMouseReport(devicePath, CreateMouseReport([], 0, 0, wheelDelta));
}
