using System.Reflection;
using Kvm.Cli;
using Kvm.Infrastructure;
using Kvm;
using Kvm.Native;
using Kvm.Rdp;
using Kvm.Usb;
using Kvm.Video;
using Kvm.Web;
using Microsoft.Extensions.Logging;

namespace Kvm;

public static class Program
{
    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var info = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    public static int Main(string[] args)
    {
        var parsed = CliParser.Parse(args, Version);
        if (parsed.ShouldExit)
        {
            (parsed.ExitCode == 0 ? Console.Out : Console.Error).WriteLine(parsed.Output);
            return parsed.ExitCode;
        }

        var logLevel = KvmLog.ParseLevel(Environment.GetEnvironmentVariable("LOG_LEVEL"));
        using var loggerFactory = KvmLog.CreateConsoleFactory(logLevel);
        KvmLog.Factory = loggerFactory;
        var log = KvmLog.For("main");
        NativeLibraries.Register();

        try
        {
            return Run(parsed.Options!, logLevel, log);
        }
        catch (Exception ex)
        {
            log.LogCritical(ex, "Fatal error: {Message}", ex.Message);
            return 1;
        }
    }

    private static int Run(CliOptions options, LogLevel logLevel, ILogger log)
    {
        var paths = SystemPaths.Default;
        var detector = new HardwareDetector(paths);
        var hw = detector.GetHardwareStatus();
        log.LogInformation("Hardware detection results:");
        log.LogInformation("  USB OTG: {Status}", hw.OtgAvailable ? "✅ Available" : "❌ Not available");
        log.LogInformation("  Video Input: {Status}", hw.VideoAvailable ? "✅ Available" : "❌ Not available");
        if (hw.BestVideoDevice is not null)
        {
            log.LogInformation("  Best video device: {Device}", hw.BestVideoDevice);
        }

        var otgSupported = hw.OtgAvailable && UsbCompositeGadget.EnsureLibcompositeLoaded(paths, log, verbose: true);
        var deps = KvmDependencies.CreateDefault(paths);
        KvmManager.PerformSystemCleanup(deps.Gadget);

        var user = Environment.GetEnvironmentVariable("KVM_USER");
        var pass = Environment.GetEnvironmentVariable("KVM_PASSWORD");
        if ((user is null) != (pass is null))
        {
            log.LogError("Both KVM_USER and KVM_PASSWORD must be set for basic authentication.");
            return 1;
        }

        if (user is not null)
        {
            log.LogInformation("🔒 Basic authentication enabled (user: {User})", user);
        }
        else
        {
            log.LogInformation("🔓 Basic authentication is disabled (KVM_USER and KVM_PASSWORD not set)");
        }

        var errors = new List<string>();
        var config = CliParser.Validate(options, errors);
        if (config is null)
        {
            foreach (var error in errors)
            {
                log.LogError("{Error}", error);
            }

            return 1;
        }

        var videoDevice = config.VideoDevice;
        var videoAvailable = false;
        if (config.AutoDetect)
        {
            log.LogInformation("No video device specified, attempting auto-detection...");
            var detected = VideoUtils.FindBestCaptureDevice(config.Width, config.Height);
            if (detected is not null)
            {
                videoDevice = detected.Device;
                videoAvailable = true;
                log.LogInformation("Auto-detected video device: {Device}", videoDevice);
            }
            else
            {
                log.LogWarning("⚠️  No suitable video capture device found!");
                log.LogWarning("   Video streaming will not be available");
                videoDevice = string.Empty;
            }
        }
        else
        {
            log.LogInformation("Validating specified video device: {Device}", videoDevice);
            if (VideoUtils.ValidateDevice(videoDevice, config.Width, config.Height, config.Fps))
            {
                videoAvailable = true;
            }
            else
            {
                log.LogWarning("⚠️  Specified device {Device} is not valid or not available!", videoDevice);
                log.LogWarning("   Video streaming will not be available");
                videoDevice = string.Empty;
            }
        }

        var enableHotplug = !videoAvailable && config.HotplugIntervalSeconds > 0;
        var ch9329Available = config.Ch9329Device.Length > 0 && File.Exists(config.Ch9329Device);
        if (!videoAvailable && !otgSupported && !ch9329Available && !enableHotplug)
        {
            log.LogError("❌ Neither video input nor USB OTG is available. Cannot start KVM service.");
            log.LogError("   Use --hotplug-interval > 0 to enable video device hotplug polling");
            return 1;
        }

        using var manager = new KvmManager(new KvmSettings
        {
            VideoDevice = videoDevice,
            AudioDevice = config.AudioDevice,
            Width = config.Width,
            Height = config.Height,
            Fps = config.Fps,
            JpegQuality = config.JpegQuality,
            EcmEnabled = false,
            DisableMouse = config.DisableMouse,
            DisableEthernet = config.DisableEthernet,
            DisableMassStorage = config.DisableMassStorage,
            HotplugInterval = TimeSpan.FromSeconds(config.HotplugIntervalSeconds),
            ServerPort = config.Port,
            Ch9329Device = config.Ch9329Device,
            Ch9329Baud = config.Ch9329Baud,
            Ch9329KeySequence = config.Ch9329KeySequence,
            Ch9329InputCount = config.Ch9329InputCount,
        }, deps);

        AntiIdle? antiIdle = null;
        if (config.AntiIdle)
        {
            antiIdle = new AntiIdle(manager, TimeSpan.FromSeconds(60));
            antiIdle.Start();
            log.LogInformation("Anti-idle mouse jiggler is enabled with a {Seconds} second interval.", antiIdle.Interval.TotalSeconds);
        }

        LogBanner(log, manager, config, videoAvailable, otgSupported || manager.Ch9329Active, enableHotplug, videoDevice);

        var app = KvmServer.Build(manager, new ServerOptions
        {
            Bind = config.Bind,
            Port = config.Port,
            User = user,
            Password = pass,
            LogLevel = logLevel,
        });

        RdpServer? rdp = null;
        if (!config.DisableRdp)
        {
            rdp = new RdpServer(manager, new RdpServerOptions { Bind = config.Bind, Port = config.RdpPort, User = user, Password = pass });
            if (!rdp.Start())
            {
                rdp.Dispose();
                rdp = null;
            }
        }

        app.Lifetime.ApplicationStopping.Register(() =>
        {
            rdp?.Dispose();
            antiIdle?.Stop();
            manager.StopHotplugPolling();
        });

        log.LogInformation("Listening on http://{Bind}:{Port}", config.Bind, config.Port);
        app.Run();

        // Only now: requests that were still open have released their keys through the CH9329 or gadget devices.
        manager.Cleanup();
        return 0;
    }

    private static void LogBanner(ILogger log, KvmManager manager, KvmConfig config, bool videoAvailable, bool otgSupported, bool enableHotplug, string videoDevice)
    {
        var port = config.Port;
        string MouseLine() => manager.DisableMouse ? "❌ Disabled by command line" : manager.MouseEnabled ? "✅ Ready" : "❌ Failed to initialize";
        string EthernetLine() => manager.DisableEthernet ? "❌ Disabled by command line" : manager.EcmConfigured ? "✅ Ready" : "❌ Failed to initialize";
        string StorageLine() => manager.DisableMassStorage ? "❌ Disabled by command line"
            : manager.MassStorage?.ActualStatus().Attached == true ? "✅ Ready" : "⏸️ Idle (no image selected)";

        log.LogInformation("");
        if (videoAvailable && otgSupported)
        {
            log.LogInformation("🖥️  Ultra Low-Latency KVM Server - Full KVM Mode");
            log.LogInformation("{Line}", new string('━', 50));
            log.LogInformation("📹 Video device: {Device}", manager.VideoDevice);
            log.LogInformation("📐 Resolution: {Width}x{Height}@{Fps}fps", manager.Width, manager.Height, manager.Fps);
            log.LogInformation("🌐 Web interface: http://localhost:{Port}", port);
            log.LogInformation("📡 MJPEG stream: http://localhost:{Port}/video.mjpg", port);
            log.LogInformation("⌨️  HID keyboard: {Status}", manager.KeyboardEnabled ? "✅ Ready" : "❌ Disabled");
            log.LogInformation("🖱️  HID mouse: {Status}", MouseLine());
            log.LogInformation("🔌 Ethernet gadget: {Status}", EthernetLine());
            log.LogInformation("💾 Mass storage gadget: {Status}", StorageLine());
            log.LogInformation("⚡ Architecture: Direct V4L2 MJPEG + {Hid}", manager.Ch9329Active ? "CH9329 UART HID" : "USB HID gadget");
            log.LogInformation("🎯 Target latency: <50ms");
        }
        else if (videoAvailable)
        {
            log.LogInformation("🖥️  Ultra Low-Latency KVM Server - Video Streaming Mode");
            log.LogInformation("{Line}", new string('━', 50));
            log.LogInformation("📹 Video device: {Device}", manager.VideoDevice);
            log.LogInformation("📐 Resolution: {Width}x{Height}@{Fps}fps", manager.Width, manager.Height, manager.Fps);
            log.LogInformation("🌐 Web interface: http://localhost:{Port}", port);
            log.LogInformation("📡 MJPEG stream: http://localhost:{Port}/video.mjpg", port);
            log.LogInformation("⚠️  USB OTG not available - HID devices disabled");
            log.LogInformation("⚡ Architecture: Direct V4L2 MJPEG (video only)");
        }
        else if (otgSupported)
        {
            log.LogInformation("🖥️  Ultra Low-Latency KVM Server - Input Mode");
            log.LogInformation("{Line}", new string('━', 50));
            log.LogInformation("🌐 Web interface: http://localhost:{Port}", port);
            log.LogInformation("⌨️  HID keyboard: {Status}", manager.KeyboardEnabled ? "✅ Ready" : "❌ Disabled");
            log.LogInformation("🖱️  HID mouse: {Status}", MouseLine());
            log.LogInformation("🔌 Ethernet gadget: {Status}", EthernetLine());
            log.LogInformation("💾 Mass storage gadget: {Status}", StorageLine());
            log.LogInformation("⚡ Architecture: {Hid} (input only)", manager.Ch9329Active ? "CH9329 UART HID" : "USB HID");
            log.LogWarning("⚠️  Video input not available - video streaming disabled");
        }
        else
        {
            log.LogInformation("🖥️  Ultra Low-Latency KVM Server - Waiting for hardware");
            log.LogInformation("🌐 Web interface: http://localhost:{Port}", port);
        }

        if (enableHotplug)
        {
            log.LogInformation("🔄 Hotplug polling enabled (checking every {Seconds}s)", config.HotplugIntervalSeconds);
        }

        log.LogInformation("");
        if (otgSupported)
        {
            log.LogWarning("⚠️  Note: HID keyboard and mouse require root privileges");
            log.LogWarning("   Run with: sudo ./kvm");
        }

        log.LogInformation("");
        log.LogInformation("💡 Configuration:");
        log.LogInformation("   Video device: {Device}", videoDevice);
        log.LogInformation("   Resolution: {Width}x{Height}", config.Width, config.Height);
        log.LogInformation("   Framerate: {Fps} fps", config.Fps);
        log.LogInformation("   JPEG Quality: {Quality}", config.JpegQuality);
        log.LogInformation("   Server port: {Port}", port);
        log.LogInformation("");
    }
}
