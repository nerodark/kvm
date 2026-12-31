using Kvm.Infrastructure;
using Kvm;
using Microsoft.Extensions.Logging;

namespace Kvm.Rdp;

public abstract record RdpInputEvent;

public sealed record RdpKeyEvent(byte ScanCode, bool Extended, bool Extended1, bool Release) : RdpInputEvent;

public sealed record RdpUnicodeEvent(char Code, bool Release) : RdpInputEvent;

/// <summary>Sent when the client window regains the focus: every key is up unless told otherwise.</summary>
public sealed record RdpSynchronizeEvent : RdpInputEvent;

public sealed record RdpMouseEvent(ushort Flags, ushort X, ushort Y) : RdpInputEvent;

/// <summary>Parses client input PDUs (MS-RDPBCGR 2.2.8.1.1.3 slow-path and 2.2.8.1.2 fast-path).</summary>
public static class RdpInputParser
{
    public static List<RdpInputEvent> ParseFastPath(ReadOnlySpan<byte> pdu)
    {
        var r = new ByteReader(pdu);
        var header = r.U8();
        var count = (header >> 2) & 0x0F;
        var first = r.U8();
        if ((first & 0x80) != 0)
        {
            r.U8();
        }

        if (count == 0)
        {
            count = r.U8();
        }

        var events = new List<RdpInputEvent>(count);
        for (var i = 0; i < count && r.Remaining > 0; i++)
        {
            var eventHeader = r.U8();
            var flags = eventHeader & 0x1F;
            switch (eventHeader >> 5)
            {
                case 0: // FASTPATH_INPUT_EVENT_SCANCODE
                    events.Add(new RdpKeyEvent(r.U8(), (flags & 0x02) != 0, (flags & 0x04) != 0, (flags & 0x01) != 0));
                    break;
                case 1: // FASTPATH_INPUT_EVENT_MOUSE
                    events.Add(new RdpMouseEvent(r.U16(), r.U16(), r.U16()));
                    break;
                case 2: // FASTPATH_INPUT_EVENT_MOUSEX (extended buttons: not emulated)
                    r.Skip(6);
                    break;
                case 3: // FASTPATH_INPUT_EVENT_SYNC (the lock key states are not emulated)
                    events.Add(new RdpSynchronizeEvent());
                    break;
                case 4: // FASTPATH_INPUT_EVENT_UNICODE
                    events.Add(new RdpUnicodeEvent((char)r.U16(), (flags & 0x01) != 0));
                    break;
                case 5: // FASTPATH_INPUT_EVENT_RELMOUSE
                    r.Skip(6);
                    break;
                case 6: // FASTPATH_INPUT_EVENT_QOE_TIMESTAMP
                    r.Skip(4);
                    break;
                default:
                    throw new RdpProtocolException($"Unknown fast-path input event {eventHeader >> 5}");
            }
        }

        return events;
    }

    /// <summary>Parses TS_INPUT_PDU_DATA (the payload of a slow-path Input PDU).</summary>
    public static List<RdpInputEvent> ParseSlowPath(ReadOnlySpan<byte> payload)
    {
        var r = new ByteReader(payload);
        var count = r.U16();
        r.U16();
        var events = new List<RdpInputEvent>(count);
        for (var i = 0; i < count && r.Remaining >= 12; i++)
        {
            r.U32(); // eventTime
            var type = r.U16();
            var flags = r.U16();
            var a = r.U16();
            var b = r.U16();
            switch (type)
            {
                case 0x0000: // INPUT_EVENT_SYNC
                    events.Add(new RdpSynchronizeEvent());
                    break;
                case 0x0004: // INPUT_EVENT_SCANCODE
                    events.Add(new RdpKeyEvent((byte)a, (flags & 0x0100) != 0, (flags & 0x0200) != 0, (flags & 0x8000) != 0));
                    break;
                case 0x0005: // INPUT_EVENT_UNICODE
                    events.Add(new RdpUnicodeEvent((char)a, (flags & 0x8000) != 0));
                    break;
                case 0x8001: // INPUT_EVENT_MOUSE
                    events.Add(new RdpMouseEvent(flags, a, b));
                    break;
            }
        }

        return events;
    }
}

/// <summary>Maps PC/AT scan code set 1 (as sent by RDP clients) to USB HID keyboard usages.</summary>
public static class ScancodeMap
{
    private static readonly byte[] Base = BuildBase();
    private static readonly Dictionary<byte, byte> Extended = new()
    {
        [0x1C] = 0x58, // keypad Enter
        [0x1D] = 0xE4, // right Ctrl
        [0x35] = 0x54, // keypad /
        [0x37] = 0x46, // Print Screen
        [0x38] = 0xE6, // right Alt / AltGr
        [0x47] = 0x4A, // Home
        [0x48] = 0x52, // Up
        [0x49] = 0x4B, // Page Up
        [0x4B] = 0x50, // Left
        [0x4D] = 0x4F, // Right
        [0x4F] = 0x4D, // End
        [0x50] = 0x51, // Down
        [0x51] = 0x4E, // Page Down
        [0x52] = 0x49, // Insert
        [0x53] = 0x4C, // Delete
        [0x5B] = 0xE3, // left GUI
        [0x5C] = 0xE7, // right GUI
        [0x5D] = 0x65, // Application / Menu
        [0x5E] = 0x66, // Power
    };

    private static byte[] BuildBase()
    {
        var map = new byte[0x80];
        byte[] row1 = [0x29, 0x1E, 0x1F, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x2D, 0x2E, 0x2A, 0x2B]; // 01..0F
        byte[] row2 = [0x14, 0x1A, 0x08, 0x15, 0x17, 0x1C, 0x18, 0x0C, 0x12, 0x13, 0x2F, 0x30, 0x28, 0xE0]; // 10..1D
        byte[] row3 = [0x04, 0x16, 0x07, 0x09, 0x0A, 0x0B, 0x0D, 0x0E, 0x0F, 0x33, 0x34, 0x35, 0xE1, 0x31]; // 1E..2B
        byte[] row4 = [0x1D, 0x1B, 0x06, 0x19, 0x05, 0x11, 0x10, 0x36, 0x37, 0x38, 0xE5, 0x55, 0xE2, 0x2C, 0x39]; // 2C..3A
        byte[] row5 = [0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x53, 0x47]; // 3B..46
        byte[] keypad = [0x5F, 0x60, 0x61, 0x56, 0x5C, 0x5D, 0x5E, 0x57, 0x59, 0x5A, 0x5B, 0x62, 0x63]; // 47..53
        row1.CopyTo(map, 0x01);
        row2.CopyTo(map, 0x10);
        row3.CopyTo(map, 0x1E);
        row4.CopyTo(map, 0x2C);
        row5.CopyTo(map, 0x3B);
        keypad.CopyTo(map, 0x47);
        map[0x56] = 0x64; // ISO non-US backslash
        map[0x57] = 0x44; // F11
        map[0x58] = 0x45; // F12
        map[0x59] = 0x67; // keypad =
        map[0x64] = 0x68; // F13
        map[0x70] = 0x88; // Katakana/Hiragana
        map[0x73] = 0x87; // Ro
        map[0x79] = 0x8A; // Henkan
        map[0x7B] = 0x8B; // Muhenkan
        map[0x7D] = 0x89; // Yen
        map[0x7E] = 0x85; // keypad , (Brazil)
        return map;
    }

    /// <summary>Returns the HID usage (modifiers as 0xE0..0xE7), or 0 when the key has no mapping.</summary>
    public static byte ToHidUsage(byte scanCode, bool extended) =>
        extended
            ? Extended.GetValueOrDefault(scanCode)
            : scanCode < Base.Length ? Base[scanCode] : (byte)0;

    public static bool IsModifier(byte usage) => usage is >= 0xE0 and <= 0xE7;

    /// <summary>Modifier usage to the bit in byte 0 of the boot keyboard report.</summary>
    public static byte ModifierBit(byte usage) => (byte)(1 << (usage - 0xE0));
}

/// <summary>Applies RDP input events to the KVM: keys are held like a real keyboard, the pointer is absolute.</summary>
public sealed class RdpInputHandler(KvmManager manager, int desktopWidth, int desktopHeight)
{
    private static readonly ILogger Log = KvmLog.For("rdp");

    private const byte NumLock = 0x53;
    private const long SynchronizeGraceMs = 200;

    private readonly List<byte> _pressed = [];
    private readonly HashSet<string> _buttons = new(StringComparer.Ordinal);
    private byte _modifiers;
    private bool _swallowNumLock;
    private long _synchronizedAt = long.MinValue / 2;
    private int _x;
    private int _y;

    public byte Modifiers => _modifiers;

    public IReadOnlyList<byte> PressedKeys => _pressed;

    public void Resize(int width, int height)
    {
        desktopWidth = width;
        desktopHeight = height;
    }

    public void Handle(IEnumerable<RdpInputEvent> events)
    {
        foreach (var inputEvent in events)
        {
            switch (inputEvent)
            {
                case RdpKeyEvent key:
                    HandleKey(key);
                    break;
                case RdpUnicodeEvent { Release: false } unicode:
                    Report(manager.SendText(unicode.Code.ToString()));
                    break;
                case RdpSynchronizeEvent:
                    _synchronizedAt = Environment.TickCount64;
                    ReleaseKeys();
                    break;
                case RdpMouseEvent mouse when !manager.DisableMouse:
                    HandleMouse(mouse);
                    break;
            }
        }
    }

    /// <summary>Drops the pointer moves immediately followed by another one; everything else is kept in order.</summary>
    public static IEnumerable<RdpInputEvent> MergeMoves(IReadOnlyList<RdpInputEvent> events)
    {
        for (var i = 0; i < events.Count; i++)
        {
            if (i + 1 == events.Count || !IsMove(events[i]) || !IsMove(events[i + 1]))
            {
                yield return events[i];
            }
        }

        static bool IsMove(RdpInputEvent inputEvent) => inputEvent is RdpMouseEvent { Flags: 0x0800 };
    }

    private void HandleKey(RdpKeyEvent key)
    {
        byte usage;
        if (key.Extended1 && key.ScanCode == 0x1D)
        {
            // Pause is sent as E1 1D followed by 45 (which must not toggle Num Lock).
            usage = 0x48;
            _swallowNumLock = true;
        }
        else if (_swallowNumLock && key.ScanCode == 0x45 && !key.Extended)
        {
            if (key.Release)
            {
                _swallowNumLock = false;
            }

            return;
        }
        else
        {
            usage = ScancodeMap.ToHidUsage(key.ScanCode, key.Extended);
        }

        // When its window gets the focus, mstsc may toggle Num Lock by itself to match the local keyboard; the state of
        // the remote one is unknown here, so that would just as well turn it off.
        if (usage == NumLock && !key.Release && Environment.TickCount64 - _synchronizedAt < SynchronizeGraceMs)
        {
            return;
        }

        if (usage == 0)
        {
            Log.LogDebug("Unmapped scan code 0x{Code:x2} (extended: {Extended})", key.ScanCode, key.Extended);
            return;
        }

        var changed = ScancodeMap.IsModifier(usage)
            ? SetModifier(ScancodeMap.ModifierBit(usage), !key.Release)
            : SetKey(usage, !key.Release);
        if (changed)
        {
            Report(manager.SendKeyboardState(_modifiers, _pressed));
        }
    }

    private bool SetModifier(byte bit, bool down)
    {
        var updated = down ? (byte)(_modifiers | bit) : (byte)(_modifiers & ~bit);
        var changed = updated != _modifiers;
        _modifiers = updated;
        return changed;
    }

    private bool SetKey(byte usage, bool down)
    {
        if (down)
        {
            if (_pressed.Contains(usage))
            {
                return false; // auto-repeat: the host repeats held keys itself
            }

            if (_pressed.Count == 6)
            {
                _pressed.RemoveAt(0);
            }

            _pressed.Add(usage);
            return true;
        }

        return _pressed.Remove(usage);
    }

    private void HandleMouse(RdpMouseEvent mouse)
    {
        const ushort wheel = 0x0200, horizontalWheel = 0x0400, move = 0x0800, down = 0x8000;
        if ((mouse.Flags & horizontalWheel) != 0)
        {
            return;
        }

        if ((mouse.Flags & wheel) != 0)
        {
            var rotation = mouse.Flags & 0x01FF;
            if ((rotation & 0x0100) != 0)
            {
                rotation -= 0x200;
            }

            if (rotation != 0)
            {
                var notches = Math.Max(1, Math.Abs(rotation) / 120) * Math.Sign(rotation);
                Report(manager.SendMouseWheel(notches));
            }

            return;
        }

        _x = mouse.X;
        _y = mouse.Y;
        var button = (mouse.Flags & 0x7000) switch
        {
            0x1000 => "left",
            0x2000 => "right",
            0x4000 => "middle",
            _ => null,
        };
        if (button is not null)
        {
            if ((mouse.Flags & down) != 0)
            {
                _buttons.Add(button);
            }
            else
            {
                _buttons.Remove(button);
            }
        }
        else if ((mouse.Flags & move) == 0)
        {
            return;
        }

        Report(manager.SendMouseAbsoluteMove(Scale(_x, desktopWidth), Scale(_y, desktopHeight), [.. _buttons]));
    }

    /// <summary>Maps a desktop coordinate to the 0..32767 range of the absolute pointer.</summary>
    public static int Scale(int value, int size) => size <= 1 ? 0 : (int)((long)Math.Clamp(value, 0, size - 1) * 32767 / (size - 1));

    /// <summary>Releases everything held by this session (on disconnect).</summary>
    public void ReleaseAll()
    {
        ReleaseKeys();
        if (_buttons.Count > 0 && !manager.DisableMouse)
        {
            _buttons.Clear();
            manager.SendMouseAbsoluteMove(Scale(_x, desktopWidth), Scale(_y, desktopHeight), []);
        }
    }

    private void ReleaseKeys()
    {
        if (_modifiers != 0 || _pressed.Count > 0)
        {
            _modifiers = 0;
            _pressed.Clear();
            manager.SendKeyboardState(0, []);
        }
    }

    private static void Report(OpResult result)
    {
        if (!result.Success)
        {
            Log.LogDebug("RDP input not delivered: {Message}", result.Message);
        }
    }
}
