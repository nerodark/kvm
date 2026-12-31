using System.Collections.Frozen;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Hid;

/// <summary>USB HID boot keyboard emulation (port of keyboard.cr).</summary>
public sealed class HidKeyboard(IHidTransport transport)
{
    private static readonly ILogger Log = KvmLog.For("HIDKeyboard");

    /// <summary>Modifier bits for byte 0 of the report.</summary>
    public static readonly FrozenDictionary<string, byte> Kmod = new Dictionary<string, byte>
    {
        ["ctrl"] = 0x01,
        ["left-ctrl"] = 0x01,
        ["right-ctrl"] = 0x10,
        ["shift"] = 0x02,
        ["left-shift"] = 0x02,
        ["right-shift"] = 0x20,
        ["alt"] = 0x04,
        ["left-alt"] = 0x04,
        ["right-alt"] = 0x40,
        ["meta"] = 0x08,
        ["left-meta"] = 0x08,
        ["right-meta"] = 0x80,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Key name / character to HID usage ID. Letters are computed dynamically.</summary>
    public static readonly FrozenDictionary<string, byte> Kvmal = new Dictionary<string, byte>
    {
        ["1"] = 0x1e, ["2"] = 0x1f, ["3"] = 0x20, ["4"] = 0x21, ["5"] = 0x22,
        ["6"] = 0x23, ["7"] = 0x24, ["8"] = 0x25, ["9"] = 0x26, ["0"] = 0x27,
        ["-"] = 0x2d, ["="] = 0x2e, ["["] = 0x2f, ["]"] = 0x30, ["\\"] = 0x31,
        [";"] = 0x33, ["'"] = 0x34, ["`"] = 0x35, [","] = 0x36, ["."] = 0x37, ["/"] = 0x38,
        ["!"] = 0x1e, ["@"] = 0x1f, ["#"] = 0x20, ["$"] = 0x21, ["%"] = 0x22,
        ["^"] = 0x23, ["&"] = 0x24, ["*"] = 0x25, ["("] = 0x26, [")"] = 0x27,
        ["_"] = 0x2d, ["+"] = 0x2e, ["{"] = 0x2f, ["}"] = 0x30, ["|"] = 0x31,
        [":"] = 0x33, ["\""] = 0x34, ["~"] = 0x35, ["<"] = 0x36, [">"] = 0x37, ["?"] = 0x38,
        ["enter"] = 0x28, ["return"] = 0x28, ["esc"] = 0x29, ["escape"] = 0x29,
        ["backspace"] = 0x2a, ["tab"] = 0x2b, ["space"] = 0x2c, ["spacebar"] = 0x2c, ["caps-lock"] = 0x39,
        ["f1"] = 0x3a, ["f2"] = 0x3b, ["f3"] = 0x3c, ["f4"] = 0x3d, ["f5"] = 0x3e, ["f6"] = 0x3f,
        ["f7"] = 0x40, ["f8"] = 0x41, ["f9"] = 0x42, ["f10"] = 0x43, ["f11"] = 0x44, ["f12"] = 0x45,
        ["insert"] = 0x49, ["home"] = 0x4a, ["pageup"] = 0x4b, ["delete"] = 0x4c, ["del"] = 0x4c,
        ["end"] = 0x4d, ["pagedown"] = 0x4e, ["right"] = 0x4f, ["left"] = 0x50, ["down"] = 0x51, ["up"] = 0x52,
        ["num-lock"] = 0x53, ["kp-enter"] = 0x58,
        ["kp1"] = 0x59, ["kp2"] = 0x5a, ["kp3"] = 0x5b, ["kp4"] = 0x5c, ["kp5"] = 0x5d,
        ["kp6"] = 0x5e, ["kp7"] = 0x5f, ["kp8"] = 0x60, ["kp9"] = 0x61, ["kp0"] = 0x62,
        ["kp."] = 0x63, ["kp/"] = 0x54, ["kp*"] = 0x55, ["kp-"] = 0x56, ["kp+"] = 0x57, ["kp="] = 0x67, ["kp,"] = 0x85,
        ["non-us-backslash"] = 0x64, ["application"] = 0x65, ["power"] = 0x66,
        ["print-screen"] = 0x46, ["scroll-lock"] = 0x47, ["pause"] = 0x48,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Characters that need the shift modifier on a US layout.</summary>
    public static readonly FrozenSet<string> ShiftedChars = new[]
    {
        "!", "@", "#", "$", "%", "^", "&", "*", "(", ")", "_", "+", "{", "}", "|", ":", "\"", "~", "<", ">", "?",
    }.ToFrozenSet(StringComparer.Ordinal);

    public const int ReportLength = 8;

    private static void ApplyModifiers(byte[] report, IEnumerable<string> modifiers)
    {
        foreach (var mod in modifiers)
        {
            if (Kmod.TryGetValue(mod.ToLowerInvariant(), out var value))
            {
                report[0] |= value;
            }
        }
    }

    /// <summary>Builds a report from raw HID usage IDs (physical key positions).</summary>
    public static byte[] CreateKeyboardReport(IReadOnlyList<byte> usages, IEnumerable<string>? modifiers = null)
    {
        var report = new byte[ReportLength];
        ApplyModifiers(report, modifiers ?? []);
        for (var i = 0; i < usages.Count && i < 6; i++)
        {
            report[2 + i] = usages[i];
        }

        return report;
    }

    /// <summary>Builds a report from key names / characters (max 6 simultaneous keys).</summary>
    public static byte[] CreateKeyboardReport(IReadOnlyList<string> keys, IEnumerable<string>? modifiers = null)
    {
        var report = new byte[ReportLength];
        var keyIndex = 0;
        ApplyModifiers(report, modifiers ?? []);

        foreach (var key in keys)
        {
            if (keyIndex >= 6)
            {
                break;
            }

            if (Kvmal.TryGetValue(key, out var val))
            {
                if (ShiftedChars.Contains(key))
                {
                    report[0] |= Kmod["shift"];
                }

                report[2 + keyIndex++] = val;
            }
            else if (key.Length == 1)
            {
                var ch = key[0];
                if (ch is >= 'a' and <= 'z')
                {
                    report[2 + keyIndex++] = (byte)(ch - 'a' + 0x04);
                }
                else if (ch is >= 'A' and <= 'Z')
                {
                    report[0] |= Kmod["shift"];
                    report[2 + keyIndex++] = (byte)(char.ToLowerInvariant(ch) - 'a' + 0x04);
                }
            }
        }

        return report;
    }

    /// <summary>Maps a character for <see cref="SendText"/>; returns false for unsupported characters.</summary>
    public static bool TryCreateCharReport(char ch, out byte[] report)
    {
        report = new byte[ReportLength];
        if (ch == ' ')
        {
            report[2] = Kvmal["space"];
        }
        else if (ch is >= 'a' and <= 'z')
        {
            report[2] = (byte)(ch - 'a' + 0x04);
        }
        else if (ch is >= 'A' and <= 'Z')
        {
            report[0] = Kmod["shift"];
            report[2] = (byte)(char.ToLowerInvariant(ch) - 'a' + 0x04);
        }
        else if (Kvmal.TryGetValue(ch.ToString(), out var val))
        {
            if (ShiftedChars.Contains(ch.ToString()))
            {
                report[0] = Kmod["shift"];
            }

            report[2] = val;
        }
        else
        {
            return false;
        }

        return true;
    }

    /// <summary>Writes with exponential backoff while the host is not reading reports (EAGAIN).</summary>
    private static bool WriteWithRetry(IHidHandle handle, ReadOnlySpan<byte> data, string operationName)
    {
        const int maxRetries = 5;
        var retryDelayMs = 1;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            var result = handle.Write(data);
            switch (result.Status)
            {
                case HidWriteStatus.Ok:
                    return true;
                case HidWriteStatus.WouldBlock when attempt < maxRetries - 1:
                    Log.LogDebug("{Operation} would block, retry {Attempt}/{Max} in {Delay}ms", operationName, attempt + 1, maxRetries, retryDelayMs);
                    Thread.Sleep(retryDelayMs);
                    retryDelayMs *= 2;
                    continue;
                case HidWriteStatus.WouldBlock:
                    Log.LogWarning("{Operation} would block after {Max} retries - host may not be reading HID reports", operationName, maxRetries);
                    return false;
                case HidWriteStatus.Incomplete:
                    Log.LogError("{Operation} incomplete: {Written}/{Size} bytes", operationName, result.Written, data.Length);
                    return false;
                default:
                    Log.LogError("{Operation} failed with errno: {Errno}", operationName, result.Errno);
                    return false;
            }
        }

        return false;
    }

    /// <summary>Writes a single report (no automatic release): used for held keys, e.g. by the RDP server.</summary>
    public void WriteReport(string devicePath, byte[] report)
    {
        using var handle = transport.Open(devicePath);
        WriteWithRetry(handle, report, "Keyboard state");
    }

    /// <summary>Sends a key press report followed by a release report.</summary>
    public void SendKeyboardReport(string devicePath, byte[] report)
    {
        using var handle = transport.Open(devicePath);
        Log.LogDebug("Writing key press: {Report}", Convert.ToHexString(report));
        var pressOk = WriteWithRetry(handle, report, "Key press");
        Thread.Sleep(1);

        // Always attempt the release, even if the press failed, so keys never get stuck.
        var releaseOk = WriteWithRetry(handle, new byte[ReportLength], "Key release");
        Log.LogDebug("HID write completed - press: {Press}, release: {Release}", pressOk, releaseOk);
    }

    public void SendText(string devicePath, string text)
    {
        foreach (var ch in text)
        {
            if (!TryCreateCharReport(ch, out var report))
            {
                Log.LogDebug("Skipping unsupported character: '{Char}' ({Code})", ch, (int)ch);
                continue;
            }

            IHidHandle handle;
            try
            {
                handle = transport.Open(devicePath);
            }
            catch (IOException)
            {
                Log.LogError("Failed to open HID device for char '{Char}'", ch);
                continue;
            }

            using (handle)
            {
                var pressOk = WriteWithRetry(handle, report, $"Text char '{ch}' press");
                Thread.Sleep(1);
                var releaseOk = WriteWithRetry(handle, new byte[ReportLength], $"Text char '{ch}' release");
                if (!(pressOk && releaseOk))
                {
                    break;
                }

                Thread.Sleep(1);
            }
        }
    }
}
