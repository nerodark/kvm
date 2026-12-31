using System.Net;
using System.Text.Json.Nodes;
using Kvm.Cli;
using Kvm.Hid;
using Kvm;
using Kvm.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace Kvm.Tests;

public class Ch9329Tests
{
    private static string Hex(byte[] frame) => Convert.ToHexString(frame).ToLowerInvariant();

    // Ported from the upstream CH9329 specs (spec/keyboard_spec.cr on nerodark/kvm ch9329-support).
    [Fact]
    public void BuildsTheDocumentedKeyboardPressFrame() =>
        Assert.Equal("57ab000208000004000000000010", Hex(Ch9329.BuildFrame(0x02, [0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00])));

    [Fact]
    public void BuildsTheDocumentedKeyboardReleaseFrame() =>
        Assert.Equal("57ab00020800000000000000000c", Hex(Ch9329.BuildFrame(0x02, new byte[8])));

    [Fact]
    public void BuildsARelativeMouseFrame() =>
        Assert.Equal("57ab00050501000a000017", Hex(Ch9329.BuildFrame(0x05, [0x01, 0x00, 0x0a, 0x00, 0x00])));

    [Fact]
    public void ChecksumWrapsToTheLowByte()
    {
        var frame = Ch9329.BuildFrame(0x02, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);

        Assert.Equal((byte)((0x57 + 0xAB + 0x02 + 0x08 + 8 * 0xFF) & 0xFF), frame[^1]);
    }

    [Fact]
    public void ConvertsMouseReportsToTheCh9329Layout()
    {
        var serial = new FakeSerial();
        var ch9329 = new Ch9329("/dev/ttyUSB0", serial);

        ch9329.MouseReport([0x01, 0xFF, 0x02, 0x00]);
        ch9329.MouseAbsoluteReport([0x02, 0x34, 0x12, 0xFF, 0x7F]);

        Assert.Equal("57ab0005050101ff02000f", Hex(serial.Frames[0]));
        Assert.Equal([0x04, 0x07, 0x02, 0x02, 0x34, 0x12, 0xFF, 0x7F, 0x00], serial.Frames[1][3..^1]);
    }

    [Fact]
    public void RejectsReportsOfTheWrongSize()
    {
        var ch9329 = new Ch9329("/dev/ttyUSB0", new FakeSerial());

        Assert.Throws<ArgumentException>(() => ch9329.KeyboardReport(new byte[7]));
        Assert.Throws<ArgumentException>(() => ch9329.MouseReport(new byte[5]));
        Assert.Throws<ArgumentException>(() => Ch9329.BuildFrame(0x02, new byte[256]));
    }

    [Fact]
    public void OpenRejectsMissingDevices() => Assert.Throws<IOException>(() => Ch9329.Open("/dev/kvm-test-missing-tty"));

    [Theory]
    [InlineData("ctrl+ctrl+#", 3, new[] { "ctrl", "ctrl", "3" })]
    [InlineData(" scroll-lock + scroll-lock + # ", 2, new[] { "scroll-lock", "scroll-lock", "2" })]
    [InlineData("++", 1, new string[0])]
    public void ExpandsKvmInputSequences(string sequence, int slot, string[] expected) =>
        Assert.Equal(expected, KvmManager.ExpandKvmInputSequence(sequence, slot));

    private static ManagerFixture Ch9329Fixture(int inputCount = 4, string sequence = "ctrl+ctrl+#", bool disableMouse = false) =>
        new(otg: true, settings: new KvmSettings
        {
            Ch9329Device = "/dev/ttyUSB0",
            Ch9329KeySequence = sequence,
            Ch9329InputCount = inputCount,
            DisableMouse = disableMouse,
        });

    [Fact]
    public void ManagerUsesCh9329InsteadOfTheUsbGadget()
    {
        using var fx = Ch9329Fixture();

        Assert.True(fx.Manager.KeyboardEnabled);
        Assert.True(fx.Manager.MouseEnabled);
        Assert.Equal(0, fx.Gadget.SetupCalls);

        var status = fx.Manager.Status();
        Assert.Equal("ch9329", (string?)status["keyboard"]!["backend"]);
        Assert.Equal("ch9329", (string?)status["mouse"]!["backend"]);
        Assert.Equal("/dev/ttyUSB0", (string?)status["keyboard"]!["device"]);
    }

    [Fact]
    public void UsbGadgetBackendIsReportedByDefault()
    {
        using var fx = new ManagerFixture();

        Assert.Equal("usb-gadget", (string?)fx.Manager.Status()["keyboard"]!["backend"]);
    }

    [Fact]
    public void KeysAndMouseGoThroughTheSerialBridge()
    {
        using var fx = Ch9329Fixture();

        fx.Manager.SendKeys(["a"]);
        fx.Manager.SendMouseMove(10, 0);
        fx.Manager.SendMouseAbsoluteMove(100, 200, []);

        Assert.Empty(fx.Hid.Writes);
        Assert.Equal("57ab000208000004000000000010", Hex(fx.Serial.Frames[0]));
        Assert.Equal("57ab00020800000000000000000c", Hex(fx.Serial.Frames[1]));
        Assert.Equal("57ab00050501000a000017", Hex(fx.Serial.Frames[2]));
        Assert.Equal(Ch9329.CmdMouseAbsolute, fx.Serial.Frames[3][3]);
    }

    [Fact]
    public void TextIsTypedAsPressReleasePairs()
    {
        using var fx = Ch9329Fixture();

        fx.Manager.SendText("Hé!");

        Assert.Equal(4, fx.Serial.Frames.Count);
        Assert.Equal([0x02, 0x00, 0x0b], fx.Serial.Frames[0][5..8]);
        Assert.Equal([0x02, 0x00, 0x1e], fx.Serial.Frames[2][5..8]);
    }

    [Fact]
    public void SwitchingInputsSendsTheConfiguredSequence()
    {
        using var fx = Ch9329Fixture();

        var result = fx.Manager.SwitchKvmInput(2);

        Assert.Equal("Sent KVM input sequence for slot 2: ctrl+ctrl+2", result.Message);
        var presses = fx.Serial.Frames.Where((_, i) => i % 2 == 0).Select(f => (f[5], f[7])).ToList();
        Assert.Equal([(0x01, 0x00), (0x01, 0x00), (0x00, 0x1f)], presses);
    }

    [Fact]
    public void SwitchingWithAnEmptySequenceFails()
    {
        using var fx = Ch9329Fixture(sequence: "");

        Assert.Equal("Empty KVM input key sequence", fx.Manager.SwitchKvmInput(1).Message);
    }

    [Fact]
    public void GadgetReconfigurationKeepsInputOnCh9329()
    {
        using var fx = Ch9329Fixture();

        fx.Manager.SetupHidDevices();

        Assert.Equal(1, fx.Gadget.SetupCalls);
        Assert.Equal("/dev/ttyUSB0", (string?)fx.Manager.Status()["keyboard"]!["device"]);
        Assert.True(fx.Manager.KeyboardEnabled);
    }

    [Fact]
    public void CleanupClosesTheSerialPort()
    {
        using var fx = Ch9329Fixture();

        fx.Manager.Cleanup();

        Assert.True(fx.Serial.Disposed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void TemplatesRenderTheInputButtons(int count)
    {
        foreach (var name in new[] { "app.ecr", "mobile.ecr" })
        {
            var html = TemplateRenderer.Render(System.Text.Encoding.UTF8.GetString(EmbeddedAssets.Template(name)), count);

            Assert.DoesNotContain("<%", html);
            Assert.Equal(count > 0, html.Contains("section-kvm-input"));
            Assert.Equal(count, html.Split("switchInput(").Length - 1);
            if (count > 0)
            {
                Assert.Contains($"switchInput({count})", html);
            }
        }
    }

    [Fact]
    public void ParsesCh9329Options()
    {
        var parsed = CliParser.Parse(["--ch9329-device=/dev/ttyUSB0", "--ch9329-baud", "115200", "--ch9329-kvm-input-key-sequence=ctrl+ctrl+#", "--ch9329-kvm-input-count=4"], "1");
        var config = CliParser.Validate(parsed.Options!, []);

        Assert.Equal(("/dev/ttyUSB0", 115200, "ctrl+ctrl+#", 4), (config!.Ch9329Device, config.Ch9329Baud, config.Ch9329KeySequence, config.Ch9329InputCount));

        var defaults = CliParser.Validate(CliParser.Parse([], "1").Options!, [])!;
        Assert.Equal(("", 9600, "", 0), (defaults.Ch9329Device, defaults.Ch9329Baud, defaults.Ch9329KeySequence, defaults.Ch9329InputCount));
    }

    [Theory]
    [InlineData("--ch9329-baud=0", "Invalid CH9329 baud rate")]
    [InlineData("--ch9329-kvm-input-count=-1", "Invalid CH9329 KVM input count")]
    public void ValidatesCh9329Options(string arg, string expected)
    {
        var errors = new List<string>();

        Assert.Null(CliParser.Validate(CliParser.Parse([arg], "1").Options!, errors));
        Assert.Equal(expected, errors[0]);
    }

    [Theory]
    [InlineData("""{"slot":2}""", true, "Sent KVM input sequence for slot 2: ctrl+ctrl+2")]
    [InlineData("""{"slot":5}""", false, "Slot must be between 1 and 4")]
    [InlineData("""{}""", false, "Slot must be between 1 and 4")]
    [InlineData("""{"slot":"2"}""", false, "Invalid request: slot is not an integer")]
    public async Task SwitchEndpoint(string body, bool success, string message)
    {
        using var fx = Ch9329Fixture();
        await using var app = KvmServer.Build(fx.Manager, new ServerOptions { LogLevel = LogLevel.None }, builder => builder.WebHost.UseTestServer());
        await app.StartAsync();

        var response = await app.GetTestClient().PostAsync("/api/switch", new StringContent(body));
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((success, message), ((bool)json["success"]!, (string)json["message"]!));
        Assert.Contains("switchInput(4)", await app.GetTestClient().GetStringAsync("/"));
    }

    [Fact]
    public async Task StaticAssetsAreNotCached()
    {
        using var fx = new ManagerFixture();
        await using var app = KvmServer.Build(fx.Manager, new ServerOptions { LogLevel = LogLevel.None }, builder => builder.WebHost.UseTestServer());
        await app.StartAsync();

        var response = await app.GetTestClient().GetAsync("/common.js");

        var cacheControl = response.Headers.CacheControl!;
        Assert.True(cacheControl.NoCache && cacheControl.NoStore && cacheControl.MustRevalidate);
        Assert.Contains("window.switchInput", await response.Content.ReadAsStringAsync());
    }
}
