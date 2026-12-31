using Kvm.Hid;

namespace Kvm.Tests;

public class HidMouseTests
{
    [Fact]
    public void RelativeReportUsesTwosComplementAndClamps()
    {
        var report = HidMouse.CreateMouseReport(["left", "middle", "bogus"], -1, 500, -500);

        Assert.Equal(new byte[] { 0x05, 0xFF, 0x7F, 0x81 }, report);
    }

    [Fact]
    public void AbsoluteReportIsLittleEndianAndClamped()
    {
        var report = HidMouse.CreateMouseAbsoluteReport(["right"], 0x1234, 40000);

        Assert.Equal(new byte[] { 0x02, 0x34, 0x12, 0xFF, 0x7F }, report);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0 }, HidMouse.CreateMouseAbsoluteReport([], -5, -5));
    }

    [Fact]
    public void ClickSendsPressThenRelease()
    {
        var transport = new FakeHidTransport();

        new HidMouse(transport).SendMouseClick("/dev/hidg1", "right");

        Assert.Equal(new byte[] { 0x02, 0, 0, 0 }, transport.Writes[0].Data);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, transport.Writes[1].Data);
    }

    [Fact]
    public void OverflowBacksOffTheReportRate()
    {
        var transport = new FakeHidTransport();
        transport.NextStatuses.Enqueue(HidWriteStatus.Overflow);
        var mouse = new HidMouse(transport);

        mouse.SendMouseWheel("/dev/hidg1", 1);

        Assert.Equal(TimeSpan.FromMilliseconds(33), mouse.MinReportInterval);
        Assert.Empty(transport.Writes);
    }
}
