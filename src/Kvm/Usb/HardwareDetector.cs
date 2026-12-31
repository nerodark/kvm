using Kvm.Infrastructure;
using Kvm.Video;
using Microsoft.Extensions.Logging;

namespace Kvm.Usb;

public sealed record HardwareStatus(bool OtgAvailable, bool VideoAvailable, string? BestVideoDevice);

/// <summary>Hardware probing used by the KVM manager (abstracted for tests).</summary>
public interface IHardwareProbe
{
    bool OtgHardwareAvailable();
    bool VideoInputAvailable();
    string? DetectBestVideoDevice(uint width = 1920, uint height = 1080);
    VideoDeviceInfo? DetectDeviceInfo(string devicePath);
}

/// <summary>Detects USB OTG controllers and V4L2 devices (port of hardware_detector.cr).</summary>
public sealed class HardwareDetector(SystemPaths paths) : IHardwareProbe
{
    private static readonly ILogger Log = KvmLog.For("hardware_detector");

    private static readonly string[] OtgControllerSuffixes = [".dwc2", ".dwc3", ".ci_hdrc", ".musb"];

    public HardwareDetector() : this(SystemPaths.Default)
    {
    }

    public bool OtgHardwareAvailable()
    {
        if (!Directory.Exists(paths.GadgetRoot))
        {
            Log.LogWarning("USB gadget configfs not available");
            return false;
        }

        try
        {
            if (!UsbCompositeGadget.EnsureLibcompositeLoaded(paths, Log, verbose: false))
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("Could not check/load libcomposite module: {Message}", ex.Message);
            return false;
        }

        var found = false;
        if (Directory.Exists(paths.UdcRoot))
        {
            var entries = Directory.GetFileSystemEntries(paths.UdcRoot);
            if (entries.Length > 0)
            {
                Log.LogDebug("Found UDC entries: {Entries}", string.Join(", ", entries.Select(Path.GetFileName)));
                found = true;
            }
        }

        if (!found && Directory.Exists(paths.PlatformDevicesRoot))
        {
            foreach (var suffix in OtgControllerSuffixes)
            {
                foreach (var path in Directory.GetDirectories(paths.PlatformDevicesRoot, "*" + suffix))
                {
                    if (File.Exists(Path.Combine(path, "dr_mode")) || File.Exists(Path.Combine(path, "otg")))
                    {
                        Log.LogDebug("Found OTG-capable USB device controller: {Path}", path);
                        found = true;
                        break;
                    }
                }

                if (found)
                {
                    break;
                }
            }
        }

        if (!found)
        {
            Log.LogWarning("No USB device controller found");
        }

        return found;
    }

    public bool VideoInputAvailable()
    {
        var devices = Directory.Exists(paths.DevRoot)
            ? Directory.GetFileSystemEntries(paths.DevRoot, "video*")
            : [];
        if (devices.Length == 0)
        {
            Log.LogWarning("No video devices found in /dev/video*");
            return false;
        }

        foreach (var device in devices)
        {
            try
            {
                using (File.OpenHandle(device, FileMode.Open, FileAccess.Read))
                {
                }

                Log.LogDebug("Found video device: {Device}", device);
                return true;
            }
            catch
            {
                // Not readable, try the next one.
            }
        }

        Log.LogWarning("No valid video devices found");
        return false;
    }

    public string? DetectBestVideoDevice(uint width = 1920, uint height = 1080)
    {
        if (!VideoInputAvailable())
        {
            return null;
        }

        try
        {
            return VideoUtils.FindBestCaptureDevice(width, height)?.Device;
        }
        catch (Exception ex)
        {
            Log.LogError("Error detecting video device: {Message}", ex.Message);
            return null;
        }
    }

    public VideoDeviceInfo? DetectDeviceInfo(string devicePath) => VideoUtils.DetectDeviceInfo(devicePath);

    public HardwareStatus GetHardwareStatus()
    {
        var otg = OtgHardwareAvailable();
        var video = VideoInputAvailable();
        return new HardwareStatus(otg, video, video ? DetectBestVideoDevice() : null);
    }
}
