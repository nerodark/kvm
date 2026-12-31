using Kvm.Cli;

namespace Kvm.Tests;

public class CliParserTests
{
    private static CliOptions Parse(params string[] args)
    {
        var result = CliParser.Parse(args, "1.2.3");
        Assert.False(result.ShouldExit, result.Output);
        return result.Options!;
    }

    [Fact]
    public void UsesTheDocumentedDefaults()
    {
        var options = Parse();

        Assert.True(options.AutoDetect);
        Assert.Equal("hw:1,0", options.AudioDevice);
        Assert.Equal("1920x1080", options.Resolution);
        Assert.Equal("30", options.Fps);
        Assert.Equal("100", options.Quality);
        Assert.Equal("3000", options.Port);
        Assert.Equal("0.0.0.0", options.Bind);
        Assert.Equal("60", options.HotplugInterval);
        Assert.False(options.AntiIdle || options.DisableMouse || options.DisableEthernet || options.DisableMassStorage);
    }

    [Fact]
    public void AcceptsShortLongAttachedAndPrefixedForms()
    {
        var options = Parse("-d", "/dev/video0", "-r720p", "--fps=60", "--quality", "80", "-p8080", "--bind=127.0.0.1",
            "--audio=hw:0,0", "--hotplug-interval=0", "--anti-idle", "--disable-mouse", "--disable-ethernet", "--disable-mass-storage");

        Assert.Equal("/dev/video0", options.Device);
        Assert.False(options.AutoDetect);
        Assert.Equal("720p", options.Resolution);
        Assert.Equal("60", options.Fps);
        Assert.Equal("80", options.Quality);
        Assert.Equal("8080", options.Port);
        Assert.Equal("127.0.0.1", options.Bind);
        Assert.Equal("hw:0,0", options.AudioDevice);
        Assert.Equal("0", options.HotplugInterval);
        Assert.True(options.AntiIdle && options.DisableMouse && options.DisableEthernet && options.DisableMassStorage);
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void HelpPrintsUsageAndExitsSuccessfully(string flag)
    {
        var result = CliParser.Parse([flag], "1.2.3");

        Assert.True(result.ShouldExit);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--hotplug-interval=SECONDS", result.Output);
    }

    [Fact]
    public void VersionPrintsTheVersion()
    {
        var result = CliParser.Parse(["--version"], "1.2.3");

        Assert.Equal(("1.2.3", 0), (result.Output, result.ExitCode));
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("-x")]
    [InlineData("positional")]
    [InlineData("--port")]
    [InlineData("--disable")]
    [InlineData("--anti-idle=yes")]
    public void InvalidArgumentsPrintShortUsageAndFail(string arg)
    {
        var result = CliParser.Parse([arg], "1.2.3");

        Assert.True(result.ShouldExit);
        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("Usage:", result.Output);
    }

    [Theory]
    [InlineData("4k", 3840u, 2160u)]
    [InlineData("UHD", 3840u, 2160u)]
    [InlineData("1440p", 2560u, 1440u)]
    [InlineData("fhd", 1920u, 1080u)]
    [InlineData("hd", 1280u, 720u)]
    [InlineData("480p", 854u, 480u)]
    [InlineData("360p", 640u, 360u)]
    [InlineData("1024x768", 1024u, 768u)]
    public void ParsesResolutions(string input, uint width, uint height)
    {
        Assert.True(CliParser.TryParseResolution(input, out var w, out var h));
        Assert.Equal((width, height), (w, h));
    }

    [Theory]
    [InlineData("1024*768")]
    [InlineData("big")]
    public void RejectsInvalidResolutions(string input) => Assert.False(CliParser.TryParseResolution(input, out _, out _));

    [Theory]
    [InlineData("--fps=0", "Invalid framerate")]
    [InlineData("--fps=61", "Invalid framerate")]
    [InlineData("--quality=0", "Invalid JPEG quality")]
    [InlineData("--quality=abc", "Invalid JPEG quality")]
    [InlineData("--port=70000", "Invalid port")]
    [InlineData("--hotplug-interval=-1", "Invalid hotplug interval")]
    [InlineData("--resolution=nope", "Invalid resolution format")]
    public void ValidationReportsTheCrystalErrorMessages(string arg, string expected)
    {
        var errors = new List<string>();

        Assert.Null(CliParser.Validate(Parse(arg), errors));
        Assert.StartsWith(expected, errors[0]);
    }

    [Fact]
    public void ValidationProducesTypedConfiguration()
    {
        var config = CliParser.Validate(Parse("-r", "720p", "-d", "/dev/video2"), []);

        Assert.NotNull(config);
        Assert.Equal((1280u, 720u, "/dev/video2", false, 3000), (config.Width, config.Height, config.VideoDevice, config.AutoDetect, config.Port));
    }
}
