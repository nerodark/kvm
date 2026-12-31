using System.Text.RegularExpressions;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Video;

public sealed record VideoDeviceInfo(
    string Device,
    string Name,
    string Driver,
    string Card,
    IReadOnlyList<string> Formats,
    IReadOnlyList<string> Resolutions,
    int MaxFps,
    bool SupportsMjpeg)
{
    public bool SupportsResolution(uint width, uint height) => Resolutions.Contains($"{width}x{height}");

    public override string ToString() =>
        $"{Device} ({Card}) - MJPEG: {(SupportsMjpeg ? "✅" : "❌")} - Formats: {string.Join(", ", Formats)} - Max FPS: {MaxFps}";
}

/// <summary>V4L2 device detection helpers (port of video_utils.cr).</summary>
public static partial class VideoUtils
{
    private static readonly ILogger Log = KvmLog.For("V4crVideoUtils");

    [GeneratedRegex(@"^\d+x\d+$")]
    private static partial Regex ResolutionRegex();

    [GeneratedRegex(@"(\d+)x(\d+)")]
    private static partial Regex AnyResolutionRegex();

    public static List<VideoDeviceInfo> DetectVideoDevices()
    {
        var devices = new List<VideoDeviceInfo>();
        for (var i = 0; i <= 9; i++)
        {
            var path = $"/dev/video{i}";
            if (!File.Exists(path))
            {
                continue;
            }

            var info = DetectDeviceInfo(path);
            if (info is not null)
            {
                devices.Add(info);
                Log.LogDebug("Found device: {Device}", info);
            }
        }

        return devices;
    }

    public static VideoDeviceInfo? DetectDeviceInfo(string devicePath)
    {
        if (string.IsNullOrEmpty(devicePath) || !OperatingSystem.IsLinux())
        {
            return null;
        }

        using var device = new V4l2Device(devicePath);
        string card, driver;
        var formats = new List<string>();
        var resolutions = new List<string>();
        var supportsMjpeg = false;
        try
        {
            device.Open();
            var capability = device.QueryCapability();
            if (!capability.VideoCapture)
            {
                Log.LogDebug("{Device}: Not a video capture device", devicePath);
                return null;
            }

            card = capability.Card;
            driver = capability.Driver;
            foreach (var format in device.SupportedFormats())
            {
                if (format.FormatName.ToUpperInvariant() is "MJPEG" or "MJPG")
                {
                    supportsMjpeg = true;
                }

                if (!formats.Contains(format.FormatName))
                {
                    formats.Add(format.FormatName);
                }

                foreach (var (width, height) in device.SupportedResolutions(format.PixelFormat))
                {
                    var res = $"{width}x{height}";
                    if (width > 0 && height > 0 && !resolutions.Contains(res))
                    {
                        resolutions.Add(res);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.LogDebug("{Device}: Error accessing device or enumerating formats/resolutions: {Message}", devicePath, ex.Message);
            return null;
        }

        if (formats.Count == 0)
        {
            return null;
        }

        var clean = resolutions.Where(r => ResolutionRegex().IsMatch(r)).Distinct().OrderBy(r => r, StringComparer.Ordinal).ToList();
        return new VideoDeviceInfo(devicePath, card, driver, card, formats, clean, 0, supportsMjpeg);
    }

    /// <summary>Prefers MJPEG devices supporting the requested resolution.</summary>
    public static VideoDeviceInfo? FindBestCaptureDevice(uint preferredWidth = 1920, uint preferredHeight = 1080)
        => SelectBestDevice(DetectVideoDevices(), preferredWidth, preferredHeight);

    public static VideoDeviceInfo? SelectBestDevice(IReadOnlyList<VideoDeviceInfo> devices, uint preferredWidth, uint preferredHeight)
    {
        if (devices.Count == 0)
        {
            Log.LogError("No video capture devices found");
            return null;
        }

        Log.LogInformation("Detected video devices:");
        for (var i = 0; i < devices.Count; i++)
        {
            Log.LogInformation("  {Index}. {Device}", i + 1, devices[i]);
        }

        var mjpeg = devices.Where(d => d.SupportsMjpeg).ToList();
        if (mjpeg.Count == 0)
        {
            Log.LogWarning("No devices support MJPEG - using first available device");
            Log.LogWarning("Note: This may result in poor streaming performance");
            return devices[0];
        }

        var target = mjpeg.FirstOrDefault(d => d.SupportsResolution(preferredWidth, preferredHeight));
        if (target is null)
        {
            Log.LogWarning("No MJPEG devices support {Width}x{Height} - using first MJPEG device", preferredWidth, preferredHeight);
            return mjpeg[0];
        }

        Log.LogInformation("Selected: {Device} - supports MJPEG at {Width}x{Height}", target.Device, preferredWidth, preferredHeight);
        return target;
    }

    public static bool ValidateDevice(string devicePath, uint width, uint height, int fps)
    {
        if (!File.Exists(devicePath))
        {
            Log.LogError("Video device {Device} does not exist", devicePath);
            return false;
        }

        var info = DetectDeviceInfo(devicePath);
        if (info is null)
        {
            Log.LogError("{Device} is not a valid video capture device", devicePath);
            return false;
        }

        if (!info.SupportsMjpeg)
        {
            Log.LogWarning("{Device} does not support MJPEG format", devicePath);
            Log.LogWarning("Available formats: {Formats}", string.Join(", ", info.Formats));
        }

        if (!info.SupportsResolution(width, height))
        {
            Log.LogWarning("{Device} does not support {Width}x{Height} resolution", devicePath, width, height);
            Log.LogWarning("Available resolutions: {Resolutions}", string.Join(", ", info.Resolutions));
        }

        if (fps > info.MaxFps)
        {
            Log.LogWarning("{Device} max FPS is {Max}, requested {Fps}", devicePath, info.MaxFps, fps);
        }

        try
        {
            using var test = new V4l2Device(devicePath);
            test.Open();
            test.SetFormat(width, height, V4l2.PixFmtMjpg);
            test.RequestBuffers(2);
            Log.LogInformation("{Device} V4L2 validation passed", devicePath);
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError("{Device} V4L2 validation failed: {Message}", devicePath, ex.Message);
            return false;
        }
    }

    /// <summary>Parses "WIDTHxHEIGHT" strings and sorts them highest resolution first (KVM manager ordering).</summary>
    public static List<string> SortQualities(IEnumerable<string> resolutions)
    {
        var parsed = new List<(uint W, uint H)>();
        foreach (var res in resolutions)
        {
            var match = AnyResolutionRegex().Match(res);
            if (match.Success && uint.TryParse(match.Groups[1].Value, out var w) && uint.TryParse(match.Groups[2].Value, out var h))
            {
                parsed.Add((w, h));
            }
        }

        return parsed.Distinct()
            .OrderByDescending(q => q.W)
            .ThenByDescending(q => q.H)
            .Select(q => $"{q.W}x{q.H}")
            .ToList();
    }
}
