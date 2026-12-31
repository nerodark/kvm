using System.Text.RegularExpressions;

namespace Kvm.Cli;

/// <summary>Raw option values as parsed from the command line (docopt semantics, same defaults).</summary>
public sealed record CliOptions
{
    public string Device { get; init; } = "auto-detect";
    public string AudioDevice { get; init; } = "hw:1,0";
    public string Resolution { get; init; } = "1920x1080";
    public string Fps { get; init; } = "30";
    public string Quality { get; init; } = "100";
    public string Port { get; init; } = "3000";
    public string Bind { get; init; } = "0.0.0.0";
    public string HotplugInterval { get; init; } = "60";
    public bool DisableMouse { get; init; }
    public bool DisableEthernet { get; init; }
    public bool DisableMassStorage { get; init; }
    public bool AntiIdle { get; init; }
    public string Ch9329Device { get; init; } = string.Empty;
    public string Ch9329Baud { get; init; } = "9600";
    public string Ch9329KeySequence { get; init; } = string.Empty;
    public string Ch9329InputCount { get; init; } = "0";
    public string RdpPort { get; init; } = "3389";
    public bool EnableRdp { get; init; }

    public bool AutoDetect => string.IsNullOrEmpty(Device) || Device == "auto-detect";
}

/// <summary>Validated configuration derived from <see cref="CliOptions"/>.</summary>
public sealed record KvmConfig(
    string VideoDevice,
    bool AutoDetect,
    string AudioDevice,
    uint Width,
    uint Height,
    int Fps,
    int JpegQuality,
    int Port,
    string Bind,
    int HotplugIntervalSeconds,
    bool DisableMouse,
    bool DisableEthernet,
    bool DisableMassStorage,
    bool AntiIdle,
    string Ch9329Device = "",
    int Ch9329Baud = 9600,
    string Ch9329KeySequence = "",
    int Ch9329InputCount = 0,
    int RdpPort = 3389,
    bool EnableRdp = false);

public sealed record CliParseResult(CliOptions? Options, string? Output, int ExitCode)
{
    public bool ShouldExit => Options is null;
}

public static partial class CliParser
{
    public const string Usage = """
        Ultra Low-Latency KVM Server

        Usage:
          kvm [options]

        Options:
          -d DEVICE, --device=DEVICE         Video device [default: auto-detect]
          -a DEVICE, --audio-device=DEVICE   Audio device [default: hw:1,0]
          -r RESOLUTION, --resolution=RESOLUTION  Video resolution WIDTHxHEIGHT [default: 1920x1080]
          -f FPS, --fps=FPS                  Video framerate [default: 30]
          -q QUALITY, --quality=QUALITY      Video JPEG quality (1-100) [default: 100]
          -p PORT, --port=PORT               HTTP server port [default: 3000]
          -b ADDRESS, --bind=ADDRESS         Address to bind to [default: 0.0.0.0]
          --disable-mouse                   Disable USB mouse gadget
          --disable-ethernet                 Disable USB ethernet gadget
          --disable-mass-storage             Disable USB mass storage gadget
          --anti-idle                        Enable anti-idle mouse jiggler every 60 seconds
          --hotplug-interval=SECONDS         Video device hotplug polling interval [default: 60]
          --ch9329-device=DEVICE             Use a CH9329 UART-to-USB-HID bridge
          --ch9329-baud=BAUD                 CH9329 UART baud rate [default: 9600]
          --ch9329-kvm-input-key-sequence=SEQ  KVM input switch key sequence; "#" is the input slot
          --ch9329-kvm-input-count=COUNT       Number of KVM inputs to expose in the UI
          --rdp-port=PORT                    RDP server port (mstsc / any RDP client) [default: 3389]
          --enable-rdp                       Enable the RDP server (disabled by default)
          -h, --help                         Show this help
          --version                          Show version

        Environment Variables:
          LOG_LEVEL                          Log level (debug, info, warn, error, fatal) [default: info]
          KVM_USER                            Username for the web UI (basic auth) and RDP (NLA)
          KVM_PASSWORD                        Password for the web UI (basic auth) and RDP (NLA)

        Examples:
          sudo ./kvm                          # Auto-detect video device, 1080p@30fps
          sudo ./kvm -r 720p -f 60            # Auto-detect device, HD 720p at 60fps
          sudo ./kvm -d /dev/video0 -r 4k     # Specific device, 4K resolution
          sudo ./kvm -r 1280x720 -p 8080      # Custom resolution, port 8080
          LOG_LEVEL=debug sudo ./kvm          # Enable debug logging
        """;

    private const string ShortUsage = """
        Usage:
          kvm [options]
        """;

    private static readonly Dictionary<string, string> ShortToLong = new(StringComparer.Ordinal)
    {
        ["-d"] = "--device",
        ["-a"] = "--audio-device",
        ["-r"] = "--resolution",
        ["-f"] = "--fps",
        ["-q"] = "--quality",
        ["-p"] = "--port",
        ["-b"] = "--bind",
        ["-h"] = "--help",
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--device", "--audio-device", "--resolution", "--fps", "--quality", "--port", "--bind", "--hotplug-interval",
        "--ch9329-device", "--ch9329-baud", "--ch9329-kvm-input-key-sequence", "--ch9329-kvm-input-count", "--rdp-port",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.Ordinal)
    {
        "--disable-mouse", "--disable-ethernet", "--disable-mass-storage", "--anti-idle", "--help", "--version", "--enable-rdp",
    };

    public static CliParseResult Parse(IReadOnlyList<string> args, string version)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string name;
            string? inlineValue = null;

            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
            {
                var eq = arg.IndexOf('=');
                var rawName = eq >= 0 ? arg[..eq] : arg;
                inlineValue = eq >= 0 ? arg[(eq + 1)..] : null;
                var resolved = ResolveLong(rawName);
                if (resolved is null)
                {
                    return Error();
                }

                name = resolved;
            }
            else if (arg.StartsWith('-') && arg.Length >= 2 && arg != "--")
            {
                if (!ShortToLong.TryGetValue(arg[..2], out var longName))
                {
                    return Error();
                }

                name = longName;
                if (arg.Length > 2)
                {
                    inlineValue = arg[2..];
                }
            }
            else
            {
                return Error();
            }

            if (ValueOptions.Contains(name))
            {
                if (inlineValue is null)
                {
                    if (i + 1 >= args.Count)
                    {
                        return Error();
                    }

                    inlineValue = args[++i];
                }

                values[name] = inlineValue;
            }
            else
            {
                if (inlineValue is not null)
                {
                    return Error();
                }

                flags.Add(name);
            }
        }

        if (flags.Contains("--help"))
        {
            return new CliParseResult(null, Usage, 0);
        }

        if (flags.Contains("--version"))
        {
            return new CliParseResult(null, version, 0);
        }

        var options = new CliOptions();
        options = options with
        {
            Device = values.GetValueOrDefault("--device", options.Device),
            AudioDevice = values.GetValueOrDefault("--audio-device", options.AudioDevice),
            Resolution = values.GetValueOrDefault("--resolution", options.Resolution),
            Fps = values.GetValueOrDefault("--fps", options.Fps),
            Quality = values.GetValueOrDefault("--quality", options.Quality),
            Port = values.GetValueOrDefault("--port", options.Port),
            Bind = values.GetValueOrDefault("--bind", options.Bind),
            HotplugInterval = values.GetValueOrDefault("--hotplug-interval", options.HotplugInterval),
            DisableMouse = flags.Contains("--disable-mouse"),
            DisableEthernet = flags.Contains("--disable-ethernet"),
            DisableMassStorage = flags.Contains("--disable-mass-storage"),
            AntiIdle = flags.Contains("--anti-idle"),
            Ch9329Device = values.GetValueOrDefault("--ch9329-device", options.Ch9329Device),
            Ch9329Baud = values.GetValueOrDefault("--ch9329-baud", options.Ch9329Baud),
            Ch9329KeySequence = values.GetValueOrDefault("--ch9329-kvm-input-key-sequence", options.Ch9329KeySequence),
            Ch9329InputCount = values.GetValueOrDefault("--ch9329-kvm-input-count", options.Ch9329InputCount),
            RdpPort = values.GetValueOrDefault("--rdp-port", options.RdpPort),
            EnableRdp = flags.Contains("--enable-rdp"),
        };
        return new CliParseResult(options, null, 0);

        static CliParseResult Error() => new(null, ShortUsage, 1);
    }

    /// <summary>Docopt accepts unambiguous prefixes of long options.</summary>
    private static string? ResolveLong(string name)
    {
        if (ValueOptions.Contains(name) || FlagOptions.Contains(name))
        {
            return name;
        }

        var matches = ValueOptions.Concat(FlagOptions).Where(o => o.StartsWith(name, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    [GeneratedRegex(@"^(\d+)x(\d+)$")]
    private static partial Regex ResolutionRegex();

    /// <summary>Resolves shortcuts (4k/uhd, 1440p/qhd, 1080p/fhd, 720p/hd, 480p, 360p) or WIDTHxHEIGHT.</summary>
    public static bool TryParseResolution(string resolution, out uint width, out uint height)
    {
        (width, height) = resolution.ToLowerInvariant() switch
        {
            "4k" or "uhd" => (3840u, 2160u),
            "1440p" or "qhd" => (2560u, 1440u),
            "1080p" or "fhd" => (1920u, 1080u),
            "720p" or "hd" => (1280u, 720u),
            "480p" => (854u, 480u),
            "360p" => (640u, 360u),
            _ => (0u, 0u),
        };
        if (width != 0)
        {
            return true;
        }

        var match = ResolutionRegex().Match(resolution);
        return match.Success
               && uint.TryParse(match.Groups[1].Value, out width)
               && uint.TryParse(match.Groups[2].Value, out height);
    }

    /// <summary>Validates option values with the same rules and messages as the Crystal main.</summary>
    public static KvmConfig? Validate(CliOptions options, List<string> errors)
    {
        if (!TryParseResolution(options.Resolution, out var width, out var height))
        {
            errors.Add("Invalid resolution format. Use WIDTHxHEIGHT (e.g., 1920x1080) or shortcuts:");
            errors.Add("  4k/uhd (3840x2160), 1440p/qhd (2560x1440), 1080p/fhd (1920x1080)");
            errors.Add("  720p/hd (1280x720), 480p (854x480), 360p (640x360)");
            return null;
        }

        if (!int.TryParse(options.Fps, out var fps) || fps <= 0 || fps > 60)
        {
            errors.Add("Invalid framerate. Must be between 1 and 60");
            return null;
        }

        if (!int.TryParse(options.Quality, out var quality) || quality <= 0 || quality > 100)
        {
            errors.Add("Invalid JPEG quality. Must be between 1 and 100");
            return null;
        }

        if (!int.TryParse(options.Port, out var port) || port <= 0 || port > 65535)
        {
            errors.Add("Invalid port. Must be between 1 and 65535");
            return null;
        }

        if (!int.TryParse(options.Ch9329Baud, out var baud) || baud <= 0)
        {
            errors.Add("Invalid CH9329 baud rate");
            return null;
        }

        if (!int.TryParse(options.Ch9329InputCount, out var inputCount) || inputCount < 0)
        {
            errors.Add("Invalid CH9329 KVM input count");
            return null;
        }

        if (!int.TryParse(options.RdpPort, out var rdpPort) || rdpPort <= 0 || rdpPort > 65535)
        {
            errors.Add("Invalid RDP port. Must be between 1 and 65535");
            return null;
        }

        if (!int.TryParse(options.HotplugInterval, out var hotplug) || hotplug < 0)
        {
            errors.Add("Invalid hotplug interval. Must be 0 or positive");
            return null;
        }

        return new KvmConfig(
            options.AutoDetect ? string.Empty : options.Device,
            options.AutoDetect,
            options.AudioDevice,
            width,
            height,
            fps,
            quality,
            port,
            options.Bind,
            hotplug,
            options.DisableMouse,
            options.DisableEthernet,
            options.DisableMassStorage,
            options.AntiIdle,
            options.Ch9329Device,
            baud,
            options.Ch9329KeySequence,
            inputCount,
            rdpPort,
            options.EnableRdp);
    }
}
