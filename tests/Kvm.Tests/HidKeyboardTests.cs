using Kvm.Hid;

namespace Kvm.Tests;

public class HidKeyboardTests
{
    // Ported from spec/keyboard_spec.cr
    [Fact]
    public void CreatesStandardUsbHidReportsFromPhysicalUsages()
    {
        var report = HidKeyboard.CreateKeyboardReport([(byte)0x04], ["left-shift"]);

        Assert.Equal(8, report.Length);
        Assert.Equal(0x02, report[0]);
        Assert.Equal(0x04, report[2]);
        Assert.Equal(0, report[3]);
    }

    [Fact]
    public void PreservesRightAltForAltGrCombinations()
    {
        var report = HidKeyboard.CreateKeyboardReport([(byte)0x1f], ["right-alt"]);

        Assert.Equal(0x40, report[0]);
        Assert.Equal(0x1f, report[2]);
    }

    [Fact]
    public void SupportsTheNonUsBackslashUsageUsedByIsoKeyboards()
    {
        var report = HidKeyboard.CreateKeyboardReport([(byte)0x64]);

        Assert.Equal(0x64, report[2]);
    }

    [Fact]
    public void UsageReportKeepsAtMostSixKeys()
    {
        var report = HidKeyboard.CreateKeyboardReport([(byte)4, (byte)5, (byte)6, (byte)7, (byte)8, (byte)9, (byte)10]);

        Assert.Equal(new byte[] { 0, 0, 4, 5, 6, 7, 8, 9 }, report);
    }

    [Theory]
    [InlineData("a", 0x00, 0x04)]
    [InlineData("z", 0x00, 0x1d)]
    [InlineData("A", 0x02, 0x04)]
    [InlineData("1", 0x00, 0x1e)]
    [InlineData("!", 0x02, 0x1e)]
    [InlineData("?", 0x02, 0x38)]
    [InlineData("enter", 0x00, 0x28)]
    [InlineData("f12", 0x00, 0x45)]
    [InlineData("kp,", 0x00, 0x85)]
    [InlineData("non-us-backslash", 0x00, 0x64)]
    public void MapsKeyNamesAndCharacters(string key, byte modifier, byte usage)
    {
        var report = HidKeyboard.CreateKeyboardReport([key]);

        Assert.Equal(modifier, report[0]);
        Assert.Equal(usage, report[2]);
    }

    [Fact]
    public void CombinesModifiersCaseInsensitivelyAndIgnoresUnknownOnes()
    {
        var report = HidKeyboard.CreateKeyboardReport(["delete"], ["CTRL", "alt", "hyper"]);

        Assert.Equal(0x05, report[0]);
        Assert.Equal(0x4c, report[2]);
    }

    [Fact]
    public void KeyNamesAreCaseSensitiveAndUnknownKeysAreSkipped()
    {
        var report = HidKeyboard.CreateKeyboardReport(["Enter", "unknown", "b"]);

        Assert.Equal(0x05, report[2]);
        Assert.Equal(0, report[3]);
    }

    [Theory]
    [InlineData(' ', 0x00, 0x2c)]
    [InlineData('Q', 0x02, 0x14)]
    [InlineData('"', 0x02, 0x34)]
    [InlineData('/', 0x00, 0x38)]
    public void CreatesTextCharacterReports(char ch, byte modifier, byte usage)
    {
        Assert.True(HidKeyboard.TryCreateCharReport(ch, out var report));
        Assert.Equal(modifier, report[0]);
        Assert.Equal(usage, report[2]);
    }

    [Fact]
    public void RejectsCharactersWithoutUsMapping() => Assert.False(HidKeyboard.TryCreateCharReport('é', out _));

    [Fact]
    public void SendKeyboardReportWritesPressThenRelease()
    {
        var transport = new FakeHidTransport();
        var keyboard = new HidKeyboard(transport);

        keyboard.SendKeyboardReport("/dev/hidg0", HidKeyboard.CreateKeyboardReport(["a"]));

        Assert.Equal(2, transport.Writes.Count);
        Assert.Equal(0x04, transport.Writes[0].Data[2]);
        Assert.All(transport.Writes[1].Data, b => Assert.Equal(0, b));
    }

    [Fact]
    public void RetriesWhenTheHostIsNotReading()
    {
        var transport = new FakeHidTransport();
        transport.NextStatuses.Enqueue(HidWriteStatus.WouldBlock);
        transport.NextStatuses.Enqueue(HidWriteStatus.WouldBlock);

        new HidKeyboard(transport).SendKeyboardReport("/dev/hidg0", HidKeyboard.CreateKeyboardReport(["a"]));

        Assert.Equal(2, transport.Writes.Count);
    }

    [Fact]
    public void SendTextSkipsUnsupportedCharacters()
    {
        var transport = new FakeHidTransport();

        new HidKeyboard(transport).SendText("/dev/hidg0", "Hé!");

        var presses = transport.Writes.Where((_, i) => i % 2 == 0).Select(w => (w.Data[0], w.Data[2])).ToList();
        Assert.Equal([(0x02, 0x0b), (0x02, 0x1e)], presses);
    }

    [Fact]
    public void SendKeyboardReportFailsWhenDeviceCannotBeOpened()
    {
        var transport = new FakeHidTransport { FailOpen = true };

        Assert.Throws<IOException>(() => new HidKeyboard(transport).SendKeyboardReport("/dev/hidg0", new byte[8]));
    }
}
