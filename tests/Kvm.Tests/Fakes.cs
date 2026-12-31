using Kvm.Audio;
using Kvm.Hid;
using Kvm;
using Kvm.Usb;
using Kvm.Video;

namespace Kvm.Tests;

internal sealed class FakeHidTransport : IHidTransport
{
    public List<(string Path, byte[] Data)> Writes { get; } = [];
    public Queue<HidWriteStatus> NextStatuses { get; } = new();
    public bool FailOpen { get; set; }

    public IHidHandle Open(string devicePath)
    {
        if (FailOpen || string.IsNullOrEmpty(devicePath))
        {
            throw new IOException($"Failed to open HID device {devicePath}");
        }

        return new Handle(this, devicePath);
    }

    private sealed class Handle(FakeHidTransport owner, string path) : IHidHandle
    {
        public HidWriteResult Write(ReadOnlySpan<byte> data)
        {
            var status = owner.NextStatuses.Count > 0 ? owner.NextStatuses.Dequeue() : HidWriteStatus.Ok;
            if (status == HidWriteStatus.Ok)
            {
                owner.Writes.Add((path, data.ToArray()));
            }

            return new HidWriteResult(status, status == HidWriteStatus.Overflow ? 75 : 0, data.Length);
        }

        public void Dispose()
        {
        }
    }
}

internal sealed class FakeSerial : ISerialPort
{
    public List<byte[]> Frames { get; } = [];
    public bool Disposed { get; private set; }

    public void Write(ReadOnlySpan<byte> data) => Frames.Add(data.ToArray());

    public void Dispose() => Disposed = true;
}

internal sealed class FakeGadget : IUsbGadget
{
    private readonly GadgetDevices _devices;

    public FakeGadget(GadgetDevices devices) => _devices = devices;

    public int SetupCalls { get; private set; }
    public (bool MassStorage, string? File, bool Ecm, bool Mouse) LastSetup { get; private set; }
    public bool EcmEnabled { get; private set; }
    public string EthernetIfname => "usb0";
    public int? DnsmasqPid => null;
    public string GadgetPath { get; init; } = Path.Combine(Path.GetTempPath(), "kvm-no-gadget");

    public GadgetDevices Setup(bool enableMassStorage, string? storageFile, bool enableEcm, bool enableMouse)
    {
        SetupCalls++;
        LastSetup = (enableMassStorage, storageFile, enableEcm, enableMouse);
        return _devices with { Mouse = enableMouse ? _devices.Mouse : null, MouseAbsolute = enableMouse ? _devices.MouseAbsolute : null };
    }

    public void EnableEcmInterface() => EcmEnabled = true;
    public void DisableEcmInterface() => EcmEnabled = false;
    public void CleanupAllGadgets() { }
    public EcmStatus EcmActualStatus() => new(false, false, null, null, null, EcmEnabled);
}

internal sealed class FakeHardware : IHardwareProbe
{
    public bool Otg { get; set; }
    public bool VideoInput { get; set; }
    public string? BestDevice { get; set; }
    public VideoDeviceInfo? Info { get; set; }

    public bool OtgHardwareAvailable() => Otg;
    public bool VideoInputAvailable() => VideoInput;
    public string? DetectBestVideoDevice(uint width = 1920, uint height = 1080) => BestDevice;
    public VideoDeviceInfo? DetectDeviceInfo(string devicePath) => Info;
}

internal sealed class FakeVideoCapture(string devicePath) : IVideoCapture
{
    public bool Running { get; set; }
    public string DevicePath { get; set; } = devicePath;
    public double ActualFps => 29.5;
    public int ClientCount => 0;
    public bool DeviceAvailable => Running;
    public int? Fps { get; private set; }
    public int? Quality { get; private set; }

    public bool StartStreaming() => Running = DevicePath.Length > 0;
    public void StopStreaming() => Running = false;
    public void SetFps(int fps) => Fps = fps;
    public void SetJpegQuality(int quality) => Quality = quality;
    public VideoDeviceStatus? DeviceInfo() => Running ? new VideoDeviceStatus(DevicePath, "Fake Card", "fakedrv", "MJPG", 1280, 720) : null;
    public bool RedetectAndSwitchDevice() => false;

    public async Task<bool> StreamToAsync(Stream output, CancellationToken cancellationToken)
    {
        if (!Running)
        {
            return false;
        }

        await Kvm.Video.VideoCapture.WriteFrameAsync(output, TestFrame(), cancellationToken);
        return true;
    }

    public List<byte[]> Frames { get; } = [];

    public async Task<bool> ConsumeFramesAsync(Func<byte[], CancellationToken, ValueTask> onFrame, CancellationToken cancellationToken)
    {
        if (!Running)
        {
            return false;
        }

        foreach (var frame in Frames)
        {
            await onFrame(frame, cancellationToken);
        }

        await Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
        return true;
    }

    private static byte[] TestFrame()
    {
        var frame = new byte[1200];
        frame[0] = 0xFF;
        frame[1] = 0xD8;
        frame[^2] = 0xFF;
        frame[^1] = 0xD9;
        return frame;
    }
}

internal sealed class FakeAudio : IAudioStreamer
{
    public bool Running => false;
    public int ClientCount => 0;
    public void StartStreaming() { }
    public void StopStreaming() { }
    public Task StreamToAsync(Stream output, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>PCM blocks delivered to each RDP client.</summary>
    public List<byte[]> PcmBlocks { get; } = [];

    public TimeSpan PcmInterval { get; set; } = TimeSpan.FromMilliseconds(20);

    public async Task ConsumePcmAsync(Func<byte[], CancellationToken, ValueTask> onBlock, CancellationToken cancellationToken)
    {
        foreach (var block in PcmBlocks)
        {
            await onBlock(block, cancellationToken);
            await Task.Delay(PcmInterval, cancellationToken);
        }
    }
}

/// <summary>Builds a <see cref="KvmManager"/> wired to fakes, with real temp files standing in for /dev/hidg*.</summary>
internal sealed class ManagerFixture : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("kvm-tests-").FullName;
    public FakeHidTransport Hid { get; } = new();
    public FakeSerial Serial { get; } = new();
    public FakeHardware Hardware { get; } = new();
    public FakeGadget Gadget { get; }
    public List<FakeVideoCapture> Captures { get; } = [];
    public FakeAudio Audio { get; } = new();
    public KvmManager Manager { get; }

    public ManagerFixture(bool otg = true, string? videoDevice = null, KvmSettings? settings = null, VideoDeviceInfo? info = null)
    {
        var keyboard = Touch("hidg0");
        var mouse = Touch("hidg1");
        var mouseAbs = Touch("hidg2");
        Gadget = new FakeGadget(new GadgetDevices(keyboard, mouse, mouseAbs, null, "usb0"));
        Hardware.Otg = otg;
        Hardware.Info = info;
        var deps = new KvmDependencies
        {
            Gadget = Gadget,
            Hardware = Hardware,
            HidTransport = Hid,
            VideoFactory = (device, _, _, _, _) =>
            {
                var capture = new FakeVideoCapture(device);
                Captures.Add(capture);
                return capture;
            },
            AudioFactory = _ => Audio,
            Ch9329Factory = (device, _) => new Ch9329(device, Serial),
        };
        settings ??= new KvmSettings();
        Manager = new KvmManager(settings with
        {
            VideoDevice = videoDevice ?? settings.VideoDevice,
            HotplugInterval = TimeSpan.Zero,
            DiskImagesDirectory = Path.Combine(Root, "disk-images"),
        }, deps);
    }

    public string Touch(string name)
    {
        var path = Path.Combine(Root, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    public void Dispose()
    {
        Manager.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
