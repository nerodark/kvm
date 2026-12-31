using System.Text.Json.Nodes;
using Kvm;
using Kvm.Video;
using Kvm.Web;

namespace Kvm.Tests;

public class KvmManagerTests
{
    private static VideoDeviceInfo Info(params string[] resolutions) =>
        new("/dev/video0", "Cam", "uvcvideo", "Cam", ["MJPG"], resolutions, 0, true);

    [Fact]
    public void SortsQualitiesHighestFirstWithoutDuplicates()
    {
        Assert.Equal(["1920x1080", "1280x720", "1280x480", "640x480"],
            VideoUtils.SortQualities(["640x480", "1280x720", "1920x1080", "1280x720", "1280x480", "junk"]));
    }

    [Fact]
    public void StartsVideoAndDetectsQualitiesWhenTheDeviceExists()
    {
        var device = Path.GetTempFileName();
        try
        {
            using var fx = new ManagerFixture(videoDevice: device, info: Info("640x480", "1920x1080"));

            Assert.True(fx.Manager.VideoRunning);
            Assert.Equal(["1920x1080", "640x480"], fx.Manager.AvailableQualities);
            var video = fx.Manager.Status()["video"]!.AsObject();
            Assert.Equal("running", (string?)video["status"]);
            Assert.Equal("Fake Card", (string?)video["card"]);
            Assert.Equal("http://localhost:3000/video.mjpg", (string?)video["stream_url"]);
        }
        finally
        {
            File.Delete(device);
        }
    }

    [Fact]
    public void FallsBackTo640x480WhenNoQualityIsDetected()
    {
        var device = Path.GetTempFileName();
        try
        {
            using var fx = new ManagerFixture(videoDevice: device);

            Assert.Equal(["640x480"], fx.Manager.AvailableQualities);
        }
        finally
        {
            File.Delete(device);
        }
    }

    [Fact]
    public void MissingVideoDeviceDisablesVideo()
    {
        using var fx = new ManagerFixture(videoDevice: "/dev/does-not-exist");

        Assert.Equal(string.Empty, fx.Manager.VideoDevice);
        Assert.False(fx.Manager.VideoRunning);
        Assert.Empty(fx.Manager.AvailableQualities);
    }

    [Theory]
    [InlineData("jpeg:50", true)]
    [InlineData("jpeg:0", false)]
    [InlineData("jpeg:101", false)]
    [InlineData("jpeg:x", false)]
    [InlineData("jpeg:1:2", false)]
    [InlineData("fps:15", true)]
    [InlineData("fps:61", false)]
    [InlineData("800x600", false)]
    public void ParsesQualityStrings(string quality, bool expected)
    {
        using var fx = new ManagerFixture();

        Assert.Equal(expected, fx.Manager.SetVideoQuality(quality));
    }

    [Fact]
    public void QualityChangesArePropagatedToTheCapture()
    {
        using var fx = new ManagerFixture();

        fx.Manager.SetVideoQuality("jpeg:42");
        fx.Manager.SetVideoQuality("fps:12");

        Assert.Equal((42, 12), (fx.Captures[^1].Quality, fx.Captures[^1].Fps));
        Assert.Equal((42, 12), (fx.Manager.JpegQuality, fx.Manager.Fps));
    }

    [Fact]
    public void ChangingResolutionRecreatesTheCapture()
    {
        var device = Path.GetTempFileName();
        try
        {
            using var fx = new ManagerFixture(videoDevice: device, info: Info("1280x720", "640x480"), settings: new KvmSettings { Width = 1280, Height = 720 });

            Assert.True(fx.Manager.SetVideoQuality("640x480"));

            Assert.Equal("640x480", fx.Manager.SelectedQuality);
            Assert.False(fx.Captures[0].Running);
            Assert.True(fx.Captures[^1].Running);
        }
        finally
        {
            File.Delete(device);
        }
    }

    [Fact]
    public void SetsUpHidDevicesWhenOtgIsAvailable()
    {
        using var fx = new ManagerFixture(otg: true);

        Assert.True(fx.Manager.KeyboardEnabled);
        Assert.True(fx.Manager.MouseEnabled);
        Assert.Equal(1, fx.Gadget.SetupCalls);
        Assert.Equal((false, (string?)null, false, true), fx.Gadget.LastSetup);
    }

    [Fact]
    public void WithoutOtgInputIsUnavailable()
    {
        using var fx = new ManagerFixture(otg: false);

        Assert.False(fx.Manager.KeyboardEnabled);
        Assert.Equal("Keyboard not available", fx.Manager.SendText("hi").Message);
        Assert.Equal("Mouse not available", fx.Manager.SendMouseClick("left").Message);
        Assert.Equal(0, fx.Gadget.SetupCalls);
    }

    [Fact]
    public void DisableMouseSkipsMouseFunctions()
    {
        using var fx = new ManagerFixture(settings: new KvmSettings { DisableMouse = true });

        Assert.False(fx.Manager.MouseEnabled);
        Assert.False(fx.Gadget.LastSetup.Mouse);
        Assert.Equal("Absolute mouse not available", fx.Manager.SendMouseAbsoluteMove(1, 2, []).Message);
    }

    [Fact]
    public void SendKeysWritesAReportAndClearsPressedState()
    {
        using var fx = new ManagerFixture();

        var first = fx.Manager.SendKeys(["a"], ["ctrl"]);
        var second = fx.Manager.SendKeys(["a"]);

        Assert.True(first.Success);
        Assert.Equal("Keys sent: a", first.Message);
        Assert.True(second.Success);
        Assert.Equal(0x01, fx.Hid.Writes[0].Data[0]);
        Assert.Equal(0x04, fx.Hid.Writes[0].Data[2]);
    }

    [Fact]
    public void MousePressIsHeldDuringMovesUntilReleased()
    {
        using var fx = new ManagerFixture();

        fx.Manager.SendMousePress("left");
        var move = fx.Manager.SendMouseMove(3, -3);
        fx.Manager.SendMouseRelease("left");

        Assert.Equal("Mouse move sent: 3, -3 with buttons: [\"left\"]", move.Message);
        Assert.Equal(new byte[] { 0x01, 3, 0xFD, 0 }, fx.Hid.Writes[1].Data);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, fx.Hid.Writes[2].Data);
    }

    [Fact]
    public void ReleaseAllKeysSendsEmptyReports()
    {
        using var fx = new ManagerFixture();
        fx.Manager.SendMousePress("right");

        var result = fx.Manager.ReleaseAllKeys();

        Assert.True(result.Success);
        Assert.Contains(fx.Hid.Writes, w => w.Data.Length == 4 && w.Data.All(b => b == 0));
    }

    [Theory]
    [InlineData("ubuntu.iso", "ubuntu.img")]
    [InlineData("disk.img.gz", "disk.img.img")]
    [InlineData("my disk (1).QCOW2", "my_disk__1_.img")]
    [InlineData("noext", "noext.img")]
    public void SanitisesUploadedImageNames(string original, string expected)
        => Assert.Equal(expected, KvmManager.ImageFileNameFor(original));

    [Fact]
    public void EnsureDecompressedImageRejectsTraversalAndMissingFiles()
    {
        using var fx = new ManagerFixture();

        Assert.False(fx.Manager.EnsureDecompressedImage("../secret").Success);
        Assert.False(fx.Manager.EnsureDecompressedImage("missing.img").Success);
        Assert.Equal((true, (string?)null, (string?)null), fx.Manager.EnsureDecompressedImage(null));
    }

    [Fact]
    public void StatusMatchesTheCrystalShape()
    {
        using var fx = new ManagerFixture(otg: false, settings: new KvmSettings { DisableMassStorage = true });

        var status = fx.Manager.Status();

        Assert.Equal(["video", "keyboard", "mouse", "storage", "ecm", "disabled"], status.Select(p => p.Key));
        Assert.Equal("stopped", (string?)status["video"]!["status"]);
        Assert.Equal("""{"attached":false,"image":null,"readonly":false}""", status["storage"]!.ToJsonString());
        Assert.True((bool)status["disabled"]!["mass_storage"]!);
    }

    [Fact]
    public async Task HotplugDetectsANewDeviceAndNotifiesClients()
    {
        var device = Path.GetTempFileName();
        try
        {
            using var fx = new ManagerFixture(info: Info("1280x720"));
            fx.Hardware.VideoInput = true;
            fx.Hardware.BestDevice = device;

            await fx.Manager.PollHotplugAsync();

            Assert.Equal(device, fx.Manager.VideoDevice);
            Assert.True(fx.Manager.VideoRunning);
            Assert.Equal(["1280x720"], fx.Manager.AvailableQualities);

            File.Delete(device);
            await fx.Manager.PollHotplugAsync();

            Assert.Equal(string.Empty, fx.Manager.VideoDevice);
            Assert.False(fx.Manager.VideoRunning);
        }
        finally
        {
            File.Delete(device);
        }
    }

    [Theory]
    [InlineData("""{"type":"ping"}""", """{"type":"pong"}""")]
    [InlineData("""{"type":"mouse_move","x":1.5}""", """{"type":"error","message":"Invalid message format"}""")]
    [InlineData("""{"type":"mouse_move","x":1,"buttons":"left"}""", null)]
    [InlineData("""[1,2]""", """{"type":"error","message":"Invalid message format"}""")]
    [InlineData("""not json""", """{"type":"error","message":"Invalid message format"}""")]
    [InlineData("""{"type":"nope"}""", """{"type":"error","message":"Unknown event type: nope"}""")]
    [InlineData("""{}""", """{"type":"error","message":"Unknown event type: "}""")]
    [InlineData("""{"type":"key_usage","usage":256}""", """{"type":"error","message":"Invalid HID keyboard usage"}""")]
    [InlineData("""{"type":"key_usage","usage":4,"modifiers":["right-alt"]}""", null)]
    [InlineData("""{"type":"text","text":""}""", """{"type":"error","message":"No text provided"}""")]
    [InlineData("""{"type":"mouse_click","button":"left"}""", """{"type":"mouse_click_result","success":true,"button":"left"}""")]
    [InlineData("""{"type":"mouse_wheel","delta":0}""", null)]
    [InlineData("""{"type":"key_combination","keys":[]}""", null)]
    public void HandlesWebSocketMessages(string message, string? expectedReply)
    {
        using var fx = new ManagerFixture();

        var replies = InputSocketHandler.HandleMessage(message, fx.Manager);

        if (expectedReply is null)
        {
            Assert.Empty(replies);
        }
        else
        {
            Assert.Equal(expectedReply, Assert.Single(replies).ToJsonString());
        }
    }

    [Fact]
    public void MouseMessagesAreRejectedWhenTheMouseIsDisabled()
    {
        using var fx = new ManagerFixture(settings: new KvmSettings { DisableMouse = true });

        var reply = Assert.Single(InputSocketHandler.HandleMessage("""{"type":"mouse_absolute","x":1,"y":2}""", fx.Manager));

        Assert.Equal("Mouse input is disabled", (string?)reply["message"]);
    }

    [Fact]
    public void KeyUsageMessageSendsThePhysicalUsage()
    {
        using var fx = new ManagerFixture();

        InputSocketHandler.HandleMessage("""{"type":"key_usage","usage":31,"modifiers":["right-alt"]}""", fx.Manager);

        Assert.Equal(new byte[] { 0x40, 0, 0x1f, 0, 0, 0, 0, 0 }, fx.Hid.Writes[0].Data);
    }

    [Fact]
    public void DeviceStatusMessageHasTheExpectedShape()
    {
        var json = WebSocketHub.DeviceStatusMessage(false, "").ToJsonString();

        Assert.Equal("""{"type":"device_status","video":{"available":false,"device":"","message":"Video device disconnected"}}""", json);
    }

    [Fact]
    public void ValidJpegDetectionChecksMarkersAndSize()
    {
        var frame = new byte[1001];
        frame[0] = 0xFF;
        frame[1] = 0xD8;
        frame[^2] = 0xFF;
        frame[^1] = 0xD9;

        Assert.True(Kvm.Video.VideoCapture.IsValidJpeg(frame));
        Assert.False(Kvm.Video.VideoCapture.IsValidJpeg(frame.AsSpan(0, 1000)));
        frame[^1] = 0;
        Assert.False(Kvm.Video.VideoCapture.IsValidJpeg(frame));
    }

    [Fact]
    public void MassStorageListingHidesStagedUploads()
    {
        using var fx = new ManagerFixture();
        var dir = fx.Manager.MassStorage!.ImagesDirectory;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.img"), "x");
        File.WriteAllText(Path.Combine(dir, ".upload-1.tmp"), "x");

        Assert.Equal(["a.img"], fx.Manager.MassStorage.AvailableImages().Select(Path.GetFileName));
        Assert.Equal("Image not found", fx.Manager.MassStorage.DeleteImage("../a.img").Message);
    }

    [Fact]
    public void StatusReportsQualitiesArray()
    {
        using var fx = new ManagerFixture();

        Assert.IsType<JsonArray>(fx.Manager.Status()["video"]!["qualities"]);
    }
}
