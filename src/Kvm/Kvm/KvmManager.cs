using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kvm.Audio;
using Kvm.Hid;
using Kvm.Infrastructure;
using Kvm.Usb;
using Kvm.Video;
using Kvm.Web;
using Microsoft.Extensions.Logging;

namespace Kvm;

public sealed record KvmSettings
{
    public string VideoDevice { get; init; } = string.Empty;
    public string AudioDevice { get; init; } = "hw:1,0";
    public uint Width { get; init; } = 640;
    public uint Height { get; init; } = 480;
    public int Fps { get; init; } = 30;
    public int JpegQuality { get; init; } = 100;
    public bool EcmEnabled { get; init; }
    public bool DisableMouse { get; init; }
    public bool DisableEthernet { get; init; }
    public bool DisableMassStorage { get; init; }
    public TimeSpan HotplugInterval { get; init; } = TimeSpan.FromSeconds(60);
    public int ServerPort { get; init; } = 3000;
    public string DiskImagesDirectory { get; init; } = "disk-images";
    public string Ch9329Device { get; init; } = string.Empty;
    public int Ch9329Baud { get; init; } = 9600;
    public string Ch9329KeySequence { get; init; } = string.Empty;
    public int Ch9329InputCount { get; init; }
}

/// <summary>Hardware dependencies of the manager; replaced by fakes in tests.</summary>
public sealed record KvmDependencies
{
    public required IUsbGadget Gadget { get; init; }
    public required IHardwareProbe Hardware { get; init; }
    public required IHidTransport HidTransport { get; init; }
    public required Func<string, uint, uint, int, int, IVideoCapture> VideoFactory { get; init; }
    public required Func<string, IAudioStreamer> AudioFactory { get; init; }
    public Func<string, int, Ch9329> Ch9329Factory { get; init; } = Ch9329.Open;
    public WebSocketHub WebSockets { get; init; } = new();

    public static KvmDependencies CreateDefault(SystemPaths? paths = null)
    {
        paths ??= SystemPaths.Default;
        return new KvmDependencies
        {
            Gadget = new UsbCompositeGadget(paths),
            Hardware = new HardwareDetector(paths),
            HidTransport = new LinuxHidTransport(),
            VideoFactory = (device, width, height, fps, quality) => new VideoCapture(device, width, height, fps, quality),
            AudioFactory = device => new AudioStreamer(device),
        };
    }
}

/// <summary>Central orchestrator of all KVM components (port of KVMManagerV4cr in kvm_manager.cr).</summary>
public sealed partial class KvmManager : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("KVMManagerV4cr");

    private readonly KvmDependencies _deps;
    private readonly KvmSettings _settings;
    private readonly HidKeyboard _keyboard;
    private readonly HidMouse _mouse;
    private readonly Lock _inputLock = new();
    private readonly Lock _stateLock = new();
    private readonly HashSet<string> _pressedButtons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pressedKeys = new(StringComparer.Ordinal);
    private readonly MassStorageManager? _massStorage;

    private string _videoDevice;
    private uint _width;
    private uint _height;
    private int _fps;
    private int _jpegQuality;
    private bool _ecmEnabled;
    private bool _keyboardEnabled;
    private bool _mouseEnabled;
    private string _keyboardDevice = string.Empty;
    private string? _mouseDevice;
    private string? _mouseDeviceAbsolute;
    private IVideoCapture _videoCapture;
    private IAudioStreamer _audioStreamer;
    private List<string> _detectedQualities;
    private CancellationTokenSource? _hotplug;
    private readonly Ch9329? _ch9329;

    public KvmManager(KvmSettings settings, KvmDependencies deps)
    {
        _settings = settings;
        _deps = deps;
        _keyboard = new HidKeyboard(deps.HidTransport);
        _mouse = new HidMouse(deps.HidTransport);
        _videoDevice = settings.VideoDevice;
        _width = settings.Width;
        _height = settings.Height;
        _fps = settings.Fps;
        _jpegQuality = settings.JpegQuality;
        _ecmEnabled = settings.EcmEnabled && !settings.DisableEthernet;
        DisableMouse = settings.DisableMouse;
        DisableEthernet = settings.DisableEthernet;
        DisableMassStorage = settings.DisableMassStorage;

        if (settings.Ch9329Device.Length > 0)
        {
            _ch9329 = deps.Ch9329Factory(settings.Ch9329Device, settings.Ch9329Baud);
            _keyboardDevice = settings.Ch9329Device;
            _keyboardEnabled = true;
            _mouseEnabled = !DisableMouse;
            Log.LogInformation("Using CH9329 serial HID backend on {Device}", _keyboardDevice);
        }

        if (!settings.DisableMassStorage)
        {
            _massStorage = new MassStorageManager(settings.DiskImagesDirectory, deps.Gadget.GadgetPath);
        }

        if (string.IsNullOrEmpty(_videoDevice) || !File.Exists(_videoDevice))
        {
            _videoDevice = string.Empty;
            Log.LogWarning("Video device not available - video streaming disabled");
        }

        _videoCapture = deps.VideoFactory(_videoDevice, _width, _height, _fps, _jpegQuality);
        // Audio streaming is disabled when video is disabled (same as the Crystal version).
        _audioStreamer = deps.AudioFactory(_videoDevice.Length == 0 ? string.Empty : settings.AudioDevice);

        _detectedQualities = _videoDevice.Length == 0 ? [] : DetectQualities(_videoDevice);
        if (_detectedQualities.Count == 0)
        {
            if (_videoDevice.Length == 0)
            {
                Log.LogInformation("No video device - no qualities available");
            }
            else
            {
                Log.LogWarning("No video qualities detected for {Device}. Falling back to 640x480.", _videoDevice);
                _detectedQualities.Add("640x480");
            }
        }

        // USB gadget HID devices are only set up when the CH9329 serial backend is not active.
        if (_ch9329 is not null)
        {
            Log.LogInformation("USB gadget HID setup skipped because CH9329 is active");
        }
        else if (deps.Hardware.OtgHardwareAvailable())
        {
            SetupHidDevices();
        }
        else
        {
            Log.LogWarning("USB OTG hardware not available - HID devices disabled");
            _keyboardEnabled = false;
            _mouseEnabled = false;
        }

        if (_videoDevice.Length > 0)
        {
            StartVideoStream();
        }
        else
        {
            Log.LogInformation("Video streaming not started - no video device available");
        }

        if (settings.HotplugInterval > TimeSpan.Zero)
        {
            StartHotplugPolling();
        }
    }

    public bool DisableMouse { get; }
    public bool DisableEthernet { get; }
    public bool DisableMassStorage { get; }
    public bool KeyboardEnabled => _keyboardEnabled;
    public bool MouseEnabled => _mouseEnabled;
    public string VideoDevice => _videoDevice;
    public string AudioDevice => _settings.AudioDevice;
    public uint Width => _width;
    public uint Height => _height;
    public int Fps => _fps;
    public int JpegQuality => _jpegQuality;
    public string? MouseDeviceAbsolute => _mouseDeviceAbsolute;
    public MassStorageManager? MassStorage => _massStorage;
    public IVideoCapture VideoCapture => _videoCapture;
    public IAudioStreamer AudioStreamer => _audioStreamer;
    public WebSocketHub WebSockets => _deps.WebSockets;
    public bool VideoRunning => _videoCapture.Running;
    public bool AudioRunning => _audioStreamer.Running;
    public bool HotplugActive => _hotplug is not null;
    public IReadOnlyList<string> AvailableQualities => _detectedQualities;
    public string SelectedQuality => $"{_width}x{_height}";
    public bool Ch9329Active => _ch9329 is not null;
    public int Ch9329InputCount => _settings.Ch9329InputCount;
    public string HidBackend => _ch9329 is not null ? "ch9329" : "usb-gadget";

    public bool VideoDeviceAvailable() => _videoDevice.Length > 0 && File.Exists(_videoDevice);

    public bool VideoDevicePresent() => _videoDevice.Length > 0 && VideoDeviceAvailable();

    [GeneratedRegex(@"(\d+)x(\d+)")]
    private static partial Regex ResolutionRegex();

    private List<string> DetectQualities(string device)
    {
        var info = _deps.Hardware.DetectDeviceInfo(device);
        return info is null ? [] : VideoUtils.SortQualities(info.Resolutions);
    }

    /// <summary>Accepts "jpeg:N", "fps:N" or one of the detected "WIDTHxHEIGHT" resolutions.</summary>
    public bool SetVideoQuality(string quality)
    {
        Log.LogInformation("Attempting to set video quality to: {Quality}", quality);
        if (quality.StartsWith("jpeg:", StringComparison.Ordinal))
        {
            var parts = quality.Split(':');
            if (parts.Length != 2)
            {
                Log.LogWarning("Invalid JPEG quality format: {Quality}", quality);
                return false;
            }

            if (!int.TryParse(parts[1], out var value))
            {
                Log.LogWarning("Invalid JPEG quality value: {Value}", parts[1]);
                return false;
            }

            if (value is < 1 or > 100)
            {
                Log.LogWarning("JPEG quality out of range: {Value}", value);
                return false;
            }

            _jpegQuality = value;
            _videoCapture.SetJpegQuality(value);
            Log.LogInformation("Successfully set video JPEG quality to {Quality}", value);
            return true;
        }

        if (quality.StartsWith("fps:", StringComparison.Ordinal))
        {
            var parts = quality.Split(':');
            if (parts.Length != 2)
            {
                Log.LogWarning("Invalid FPS format: {Quality}", quality);
                return false;
            }

            if (!int.TryParse(parts[1], out var value))
            {
                Log.LogWarning("Invalid FPS value: {Value}", parts[1]);
                return false;
            }

            if (value is < 1 or > 60)
            {
                Log.LogWarning("FPS out of range: {Value}", value);
                return false;
            }

            _fps = value;
            _videoCapture.SetFps(value);
            Log.LogInformation("Successfully set video FPS to {Fps}", value);
            return true;
        }

        if (_detectedQualities.Contains(quality))
        {
            var match = ResolutionRegex().Match(quality);
            if (match.Success)
            {
                var width = uint.Parse(match.Groups[1].Value);
                var height = uint.Parse(match.Groups[2].Value);
                if (width != _width || height != _height)
                {
                    Log.LogInformation("Changing resolution to {Width}x{Height}", width, height);
                    StopVideoStream();
                    _width = width;
                    _height = height;
                    _videoCapture = _deps.VideoFactory(_videoDevice, _width, _height, _fps, _jpegQuality);
                    StartVideoStream();
                }
                else
                {
                    Log.LogInformation("Resolution is already set to {Quality}, no change needed.", quality);
                }

                return true;
            }
        }

        Log.LogWarning("Unsupported quality string: {Quality}", quality);
        return false;
    }

    [GeneratedRegex("[^a-zA-Z0-9._-]")]
    private static partial Regex UnsafeNameChars();

    [GeneratedRegex(@"\.(img|raw|iso|qcow2|gz|bz2|xz|zip)$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageExtension();

    /// <summary>Sanitises the uploaded file name into "&lt;base&gt;.img" (same rules as the Crystal version).</summary>
    public static string ImageFileNameFor(string originalFileName)
    {
        var baseName = Path.GetFileName(UnsafeNameChars().Replace(originalFileName, "_"));
        baseName = ImageExtension().Replace(baseName, string.Empty, 1);
        return baseName + ".img";
    }

    /// <summary>Stores an uploaded image as raw .img, decompressing gz/bz2/xz/zip/qcow2.</summary>
    public (bool Success, string Message, string? FileName) UploadAndDecompressImage(string uploadedPath, string originalFileName)
    {
        try
        {
            var dir = _settings.DiskImagesDirectory;
            Directory.CreateDirectory(dir);
            var imgFileName = ImageFileNameFor(originalFileName);
            var destPath = Path.Combine(dir, imgFileName);
            var ext = Path.GetExtension(originalFileName).ToLowerInvariant();

            Shell.Result? result = null;
            switch (ext)
            {
                case ".gz":
                    using (var input = File.OpenRead(uploadedPath))
                    using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                    using (var output = File.Create(destPath))
                    {
                        gzip.CopyTo(output);
                    }

                    break;
                case ".zip":
                    // Equivalent of `unzip -p`: all file entries concatenated.
                    using (var archive = ZipFile.OpenRead(uploadedPath))
                    using (var output = File.Create(destPath))
                    {
                        foreach (var entry in archive.Entries.Where(e => !e.FullName.EndsWith('/')))
                        {
                            using var stream = entry.Open();
                            stream.CopyTo(output);
                        }
                    }

                    break;
                case ".bz2":
                    result = Shell.RunToFile(destPath, "bunzip2", "-c", uploadedPath);
                    break;
                case ".xz":
                    result = Shell.RunToFile(destPath, "xz", "-d", "-c", uploadedPath);
                    break;
                case ".qcow2":
                    result = Shell.Run("qemu-img", "convert", "-O", "raw", uploadedPath, destPath);
                    break;
                default:
                    File.Move(uploadedPath, destPath, overwrite: true);
                    break;
            }

            if (ext is ".gz" or ".zip" or ".bz2" or ".xz" or ".qcow2")
            {
                if (result is { Success: false })
                {
                    Log.LogError("Decompression command failed: {Output}", result.Output.Trim());
                }

                if (!File.Exists(destPath) || new FileInfo(destPath).Length == 0)
                {
                    return (false, "Decompression failed", null);
                }
            }

            return (true, "File uploaded and decompressed as .img", imgFileName);
        }
        catch (Exception ex)
        {
            return (false, $"Upload failed: {ex.Message}", null);
        }
    }

    /// <summary>Validates a selected image name and returns its absolute path (null detaches).</summary>
    public (bool Success, string? RawImage, string? Message) EnsureDecompressedImage(string? image)
    {
        if (image is null)
        {
            return (true, null, null);
        }

        try
        {
            var rawPath = Path.GetFullPath(Path.Combine(_settings.DiskImagesDirectory, image));
            if (!MassStorageManager.IsSafeFileName(image) || !File.Exists(rawPath))
            {
                return (false, null, $"Image file not found: {image}. It might not have been uploaded or decompressed correctly.");
            }

            return (true, rawPath, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public void SetupHidDevices()
    {
        lock (_stateLock)
        {
            var storageFile = DisableMassStorage ? null : _massStorage?.SelectedImage;
            var enableMassStorage = !DisableMassStorage && storageFile is not null;
            var enableMouse = !DisableMouse;

            var status = "Setting up USB HID composite gadget (keyboard";
            if (enableMouse)
            {
                status += " + mouse";
            }

            if (enableMassStorage)
            {
                status += " + mass storage";
            }

            if (_ecmEnabled)
            {
                status += " + ECM/ethernet";
            }

            Log.LogInformation("{Status})...", status);
            Log.LogInformation("Mass storage selected_image: {Image}, enable_mass_storage: {Enabled}", storageFile ?? "<none>", enableMassStorage);

            try
            {
                var devices = _deps.Gadget.Setup(enableMassStorage, storageFile, _ecmEnabled, enableMouse);
                if (_ch9329 is not null)
                {
                    // Re-run for mass storage / ECM: keyboard and mouse stay on the CH9329 backend.
                    Log.LogInformation("USB gadget reconfigured; HID input remains on CH9329 {Device}", _ch9329.Device);
                    return;
                }

                _keyboardDevice = devices.Keyboard;
                _mouseDevice = devices.Mouse;
                _mouseDeviceAbsolute = devices.MouseAbsolute;
                _keyboardEnabled = File.Exists(_keyboardDevice);
                _mouseEnabled = enableMouse && _mouseDevice is { } mouse && File.Exists(mouse);

                Log.LogInformation("HID keyboard ready: {Device}", _keyboardDevice);
                if (enableMouse)
                {
                    Log.LogInformation("HID mouse (relative) ready: {Device}", _mouseDevice);
                    Log.LogInformation("HID mouse (absolute) ready: {Device}", _mouseDeviceAbsolute);
                }
                else
                {
                    Log.LogInformation("HID mouse disabled by command line option");
                }

                if (enableMassStorage)
                {
                    Log.LogInformation("USB mass storage ready: {File}", storageFile);
                }
                else
                {
                    Log.LogInformation("USB mass storage disabled by command line option");
                }
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to setup HID composite gadget: {Message}", ex.Message);
                Log.LogError("Make sure you're running as root and USB OTG is available");
                if (_ch9329 is null)
                {
                    _keyboardEnabled = false;
                    _mouseEnabled = false;
                }
            }
        }
    }

    public bool StartVideoStream()
    {
        Log.LogInformation("Starting V4L2 video stream...");
        var success = _videoCapture.StartStreaming();
        if (success)
        {
            Log.LogInformation("V4L2 video stream started successfully");
            if (_videoCapture.DeviceInfo() is { } info)
            {
                Log.LogInformation("Device: {Card} ({Device})", info.Card, info.Device);
                Log.LogInformation("Format: {Format} {Width}x{Height}", info.Format, info.Width, info.Height);
            }
        }
        else
        {
            Log.LogError("Failed to start V4L2 video stream");
        }

        return success;
    }

    public void StopVideoStream()
    {
        Log.LogInformation("Stopping V4L2 video stream...");
        _videoCapture.StopStreaming();
        Log.LogInformation("V4L2 video stream stopped");
    }

    public void StopAudioStream()
    {
        Log.LogInformation("Stopping audio stream...");
        _audioStreamer.StopStreaming();
    }

    // --- HID backend dispatch: CH9329 serial bridge or USB gadget (/dev/hidgN) ---

    /// <summary>Sends a keyboard report as a full keystroke (press, then release).</summary>
    private void SendKeyboardReport(byte[] report)
    {
        if (_ch9329 is { } ch9329)
        {
            ch9329.KeyboardReport(report);
            Thread.Sleep(1);
            ch9329.KeyboardReport(new byte[HidKeyboard.ReportLength]);
        }
        else
        {
            _keyboard.SendKeyboardReport(_keyboardDevice, report);
        }
    }

    private void SendMouseReport(byte[] report)
    {
        if (_ch9329 is { } ch9329)
        {
            ch9329.MouseReport(report);
        }
        else if (_mouseDevice is { } device)
        {
            _mouse.SendMouseReport(device, report);
        }
    }

    private void SendTextReports(string text)
    {
        if (_ch9329 is not { } ch9329)
        {
            _keyboard.SendText(_keyboardDevice, text);
            return;
        }

        foreach (var ch in text)
        {
            if (!HidKeyboard.TryCreateCharReport(ch, out var report))
            {
                Log.LogDebug("Skipping unsupported character: '{Char}' ({Code})", ch, (int)ch);
                continue;
            }

            ch9329.KeyboardReport(report);
            Thread.Sleep(1);
            ch9329.KeyboardReport(new byte[HidKeyboard.ReportLength]);
        }
    }

    /// <summary>
    /// Sets the full keyboard state (modifier bits + up to 6 held usages) without releasing it afterwards,
    /// so keys stay down until the next state is sent. Used by the RDP server, which receives key up/down events.
    /// </summary>
    public OpResult SendKeyboardState(byte modifiers, IReadOnlyList<byte> usages)
    {
        if (!_keyboardEnabled)
        {
            return OpResult.Fail("Keyboard not available");
        }

        try
        {
            var report = new byte[HidKeyboard.ReportLength];
            report[0] = modifiers;
            for (var i = 0; i < usages.Count && i < 6; i++)
            {
                report[2 + i] = usages[i];
            }

            lock (_inputLock)
            {
                if (_ch9329 is { } ch9329)
                {
                    ch9329.KeyboardReport(report);
                }
                else
                {
                    _keyboard.WriteReport(_keyboardDevice, report);
                }
            }

            return OpResult.Ok("Keyboard state sent");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to send keyboard state: {Message}", ex.Message);
            return OpResult.Fail($"Error sending keyboard state: {ex.Message}");
        }
    }

    public OpResult SendKeyUsage(byte usage, IReadOnlyList<string> modifiers)
    {
        if (!_keyboardEnabled)
        {
            return OpResult.Fail("Keyboard not available");
        }

        try
        {
            lock (_inputLock)
            {
                SendKeyboardReport(HidKeyboard.CreateKeyboardReport([usage], modifiers));
            }

            return OpResult.Ok($"HID usage sent: 0x{usage:x}");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to send HID usage: {Message}", ex.Message);
            return OpResult.Fail($"Error sending HID usage: {ex.Message}");
        }
    }

    public OpResult SendKeys(IReadOnlyList<string> keys, IReadOnlyList<string>? modifiers = null)
    {
        lock (_inputLock)
        {
            try
            {
                var active = new List<string>();
                foreach (var key in keys)
                {
                    if (!_pressedKeys.Add(key))
                    {
                        Log.LogWarning("Key '{Key}' is already pressed, skipping to prevent duplicate", key);
                        continue;
                    }

                    active.Add(key);
                }

                if (active.Count == 0)
                {
                    return OpResult.Fail("No valid keys to send");
                }

                SendKeyboardReport(HidKeyboard.CreateKeyboardReport(active, modifiers));
                foreach (var key in active)
                {
                    _pressedKeys.Remove(key);
                }

                return OpResult.Ok($"Keys sent: {string.Join("+", active)}");
            }
            catch (Exception ex)
            {
                foreach (var key in keys)
                {
                    _pressedKeys.Remove(key);
                }

                Log.LogError("Failed to send keys: {Message}", ex.Message);
                return OpResult.Fail($"Error sending keys: {ex.Message}");
            }
        }
    }

    public OpResult SendText(string text)
    {
        if (!_keyboardEnabled)
        {
            return OpResult.Fail("Keyboard not available");
        }

        try
        {
            Log.LogDebug("Sending text: '{Text}'", text);
            lock (_inputLock)
            {
                SendTextReports(text);
            }

            return OpResult.Ok($"Text sent: {text}");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to send text: {Message}", ex.Message);
            return OpResult.Fail($"Error sending text: {ex.Message}");
        }
    }

    /// <summary>Emergency release of all keys and mouse buttons.</summary>
    public OpResult ReleaseAllKeys()
    {
        if (!_keyboardEnabled)
        {
            return OpResult.Fail("Keyboard not available");
        }

        lock (_inputLock)
        {
            try
            {
                Log.LogInformation("Releasing all stuck keys ({Count} keys)", _pressedKeys.Count);
                SendKeyboardReport(new byte[HidKeyboard.ReportLength]);
                var releasedKeys = _pressedKeys.Count;
                _pressedKeys.Clear();
                if (_pressedButtons.Count > 0)
                {
                    Log.LogInformation("Releasing stuck mouse buttons ({Count} buttons)", _pressedButtons.Count);
                    _pressedButtons.Clear();
                    SendMouseReport(HidMouse.CreateMouseReport());
                }

                return OpResult.Ok($"Released {releasedKeys} keys and {_pressedButtons.Count} mouse buttons");
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to release keys: {Message}", ex.Message);
                return OpResult.Fail($"Error releasing keys: {ex.Message}");
            }
        }
    }

    private OpResult MouseAction(string errorContext, Func<string> action)
    {
        if (!_mouseEnabled)
        {
            return OpResult.Fail("Mouse not available");
        }

        if (_mouseDevice is null && _ch9329 is null)
        {
            return OpResult.Fail("No mouse device");
        }

        try
        {
            lock (_inputLock)
            {
                return OpResult.Ok(action());
            }
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to send {Context}: {Message}", errorContext, ex.Message);
            return OpResult.Fail($"Error sending {errorContext}: {ex.Message}");
        }
    }

    private static string FormatButtons(IEnumerable<string> buttons) => "[" + string.Join(", ", buttons.Select(b => $"\"{b}\"")) + "]";

    public OpResult SendMouseClick(string button) => MouseAction("mouse click", () =>
    {
        SendMouseReport(HidMouse.CreateMouseReport([button]));
        Thread.Sleep(1);
        SendMouseReport(HidMouse.CreateMouseReport());
        return $"Mouse click sent: {button}";
    });

    public OpResult SendMouseMove(int x, int y) => MouseAction("mouse move", () =>
    {
        var buttons = _pressedButtons.ToArray();
        SendMouseReport(HidMouse.CreateMouseReport(buttons, x, y));
        return $"Mouse move sent: {x}, {y} with buttons: {FormatButtons(buttons)}";
    });

    public OpResult SendMousePress(string button) => MouseAction("mouse press", () =>
    {
        _pressedButtons.Add(button);
        SendMouseReport(HidMouse.CreateMouseReport([button]));
        return $"Mouse press sent: {button}";
    });

    public OpResult SendMouseRelease(string button) => MouseAction("mouse release", () =>
    {
        _pressedButtons.Remove(button);
        SendMouseReport(HidMouse.CreateMouseReport());
        return $"Mouse release sent: {button}";
    });

    public OpResult SendMouseWheel(int delta) => MouseAction("mouse wheel", () =>
    {
        SendMouseReport(HidMouse.CreateMouseReport([], 0, 0, delta));
        return $"Mouse wheel sent: {delta}";
    });

    public OpResult SendMouseMoveWithButtons(int x, int y, IReadOnlyList<string> buttons) => MouseAction("mouse move with buttons", () =>
    {
        SendMouseReport(HidMouse.CreateMouseReport(buttons, x, y));
        return $"Mouse move sent: {x}, {y} with explicit buttons: {FormatButtons(buttons)}";
    });

    public OpResult SendMouseAbsoluteMove(int x, int y, IReadOnlyList<string> buttons)
    {
        var absoluteDevice = _mouseDeviceAbsolute is { Length: > 0 } device ? device : null;
        if (_ch9329 is null && absoluteDevice is null)
        {
            return OpResult.Fail("Absolute mouse not available");
        }

        try
        {
            lock (_inputLock)
            {
                var report = HidMouse.CreateMouseAbsoluteReport(buttons, x, y);
                if (_ch9329 is { } ch9329)
                {
                    ch9329.MouseAbsoluteReport(report);
                }
                else
                {
                    _mouse.SendMouseAbsoluteReport(absoluteDevice!, report);
                }
            }

            return OpResult.Ok($"Absolute mouse move sent: {x}, {y} with buttons: {FormatButtons(buttons)}");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to send absolute mouse move: {Message}", ex.Message);
            return OpResult.Fail($"Error sending absolute mouse move: {ex.Message}");
        }
    }

    /// <summary>Sends one press + release; modifier names (ctrl, shift, ...) are sent as modifier-only reports.</summary>
    private void SendKeystroke(string key)
    {
        key = key.Trim();
        var lowered = key.ToLowerInvariant();
        var report = HidKeyboard.Kmod.ContainsKey(lowered)
            ? HidKeyboard.CreateKeyboardReport(Array.Empty<byte>(), [lowered])
            : HidKeyboard.CreateKeyboardReport([key]);
        SendKeyboardReport(report);
    }

    /// <summary>Expands the configured KVM switch sequence (e.g. "ctrl+ctrl+#") for a slot, "#" being the slot number.</summary>
    public static List<string> ExpandKvmInputSequence(string sequence, int slot) =>
        sequence.Split('+')
            .Select(part => part.Trim())
            .Select(part => part == "#" ? slot.ToString() : part)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToList();

    /// <summary>Sends the --ch9329-kvm-input-key-sequence keystrokes to switch the attached KVM to <paramref name="slot"/>.</summary>
    public OpResult SwitchKvmInput(int slot)
    {
        if (!_keyboardEnabled)
        {
            return OpResult.Fail("Keyboard not available");
        }

        var keys = ExpandKvmInputSequence(_settings.Ch9329KeySequence, slot);
        if (keys.Count == 0)
        {
            return OpResult.Fail("Empty KVM input key sequence");
        }

        lock (_inputLock)
        {
            foreach (var key in keys)
            {
                SendKeystroke(key);
            }
        }

        return OpResult.Ok($"Sent KVM input sequence for slot {slot}: {string.Join("+", keys)}");
    }

    public OpResult EnableEcm()
    {
        try
        {
            if (!_ecmEnabled)
            {
                Log.LogInformation("Enabling ECM/ethernet gadget and reinitializing composite device...");
                _ecmEnabled = true;
                SetupHidDevices();
            }

            _deps.Gadget.EnableEcmInterface();
            return OpResult.Ok("ECM/usb0 interface and DHCP enabled");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to enable ECM/usb0: {Message}", ex.Message);
            return OpResult.Fail($"Error enabling ECM/usb0: {ex.Message}");
        }
    }

    public OpResult DisableEcm()
    {
        try
        {
            if (_ecmEnabled)
            {
                Log.LogInformation("Disabling ECM/ethernet gadget and reinitializing composite device...");
                _ecmEnabled = false;
                SetupHidDevices();
            }

            _deps.Gadget.DisableEcmInterface();
            return OpResult.Ok("ECM/usb0 interface and DHCP disabled");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to disable ECM/usb0: {Message}", ex.Message);
            return OpResult.Fail($"Error disabling ECM/usb0: {ex.Message}");
        }
    }

    public bool EcmConfigured => _ecmEnabled;

    /// <summary>Builds the /api/status document with the same keys as the Crystal implementation.</summary>
    public JsonObject Status()
    {
        var video = _videoCapture;
        var deviceAvailable = VideoDeviceAvailable();
        var deviceAccessible = video.DeviceAvailable;
        var qualities = new JsonArray(_detectedQualities.Select(q => (JsonNode?)JsonValue.Create(q)).ToArray());

        JsonObject videoStatus;
        if (video.Running)
        {
            var info = video.DeviceInfo();
            videoStatus = new JsonObject
            {
                ["status"] = "running",
                ["device"] = _videoDevice,
                ["device_available"] = deviceAvailable,
                ["device_accessible"] = deviceAccessible,
                ["resolution"] = $"{_width}x{_height}",
                ["fps"] = _fps,
                ["actual_fps"] = video.ActualFps,
                ["stream_url"] = $"http://localhost:{_settings.ServerPort}/video.mjpg",
                ["driver"] = info?.Driver ?? "unknown",
                ["card"] = info?.Card ?? "unknown",
                ["format"] = info?.Format ?? "unknown",
                ["capture_type"] = "v4cr",
                ["qualities"] = qualities,
                ["selected_quality"] = SelectedQuality,
                ["jpeg_quality"] = _jpegQuality,
            };
        }
        else
        {
            videoStatus = new JsonObject
            {
                ["status"] = "stopped",
                ["device"] = _videoDevice,
                ["device_available"] = deviceAvailable,
                ["device_accessible"] = deviceAccessible,
                ["capture_type"] = "v4cr",
                ["qualities"] = qualities,
                ["selected_quality"] = SelectedQuality,
                ["jpeg_quality"] = _jpegQuality,
            };
        }

        JsonObject storage;
        if (!DisableMassStorage && _massStorage is { } ms)
        {
            var s = ms.ActualStatus();
            storage = new JsonObject
            {
                ["exists"] = s.Exists,
                ["attached"] = s.Attached,
                ["file"] = s.File,
                ["ro"] = s.Ro,
                ["configured"] = s.Configured,
                ["selected_image"] = s.SelectedImage,
            };
        }
        else
        {
            storage = new JsonObject { ["attached"] = false, ["image"] = null, ["readonly"] = false };
        }

        var ecm = _deps.Gadget.EcmActualStatus();
        return new JsonObject
        {
            ["video"] = videoStatus,
            ["keyboard"] = new JsonObject { ["enabled"] = _keyboardEnabled, ["device"] = _keyboardDevice, ["backend"] = HidBackend },
            ["mouse"] = new JsonObject
            {
                ["enabled"] = _mouseEnabled,
                ["device"] = _mouseDevice,
                ["backend"] = HidBackend,
                ["device_absolute"] = _mouseDeviceAbsolute,
            },
            ["storage"] = storage,
            ["ecm"] = new JsonObject
            {
                ["exists"] = ecm.Exists,
                ["up"] = ecm.Up,
                ["operstate"] = ecm.Operstate,
                ["ip"] = ecm.Ip,
                ["dnsmasq_pid"] = ecm.DnsmasqPid,
                ["enabled"] = ecm.Enabled,
            },
            ["disabled"] = new JsonObject
            {
                ["mouse"] = DisableMouse,
                ["ethernet"] = DisableEthernet,
                ["mass_storage"] = DisableMassStorage,
            },
        };
    }

    public static void PerformSystemCleanup(IUsbGadget gadget)
    {
        Log.LogInformation("Performing full system cleanup before startup...");
        gadget.CleanupAllGadgets();
        Log.LogInformation("System cleanup complete.");
    }

    /// <summary>Called when the current device fails; switches to another compatible device if possible.</summary>
    public bool HandleVideoDeviceFailure()
    {
        Log.LogWarning("Handling video device failure for {Device}", _videoDevice);
        if (_videoCapture.RedetectAndSwitchDevice())
        {
            _videoDevice = _videoCapture.DevicePath;
            Log.LogInformation("Successfully switched video device to {Device}", _videoDevice);
            return true;
        }

        Log.LogError("Failed to find alternative video device");
        return false;
    }

    private void StartHotplugPolling()
    {
        Log.LogInformation("Starting video device hotplug polling (interval: {Seconds}s)", _settings.HotplugInterval.TotalSeconds);
        var cts = new CancellationTokenSource();
        _hotplug = cts;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_settings.HotplugInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token))
                {
                    try
                    {
                        await PollHotplugAsync();
                    }
                    catch (Exception ex)
                    {
                        Log.LogError(ex, "Hotplug polling error");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        });
    }

    /// <summary>One hotplug check: handles removal of the current device or arrival of a new one.</summary>
    public async Task PollHotplugAsync()
    {
        if (_videoDevice.Length > 0)
        {
            if (!VideoDeviceAvailable())
            {
                Log.LogWarning("Hotplug: Video device {Device} removed", _videoDevice);
                await HandleVideoDeviceRemovalAsync();
            }

            return;
        }

        if (!_deps.Hardware.VideoInputAvailable())
        {
            return;
        }

        var detected = _deps.Hardware.DetectBestVideoDevice(_width, _height);
        if (detected is null)
        {
            return;
        }

        Log.LogInformation("Hotplug: Video device detected - {Device}", detected);
        _videoDevice = detected;
        _videoCapture = _deps.VideoFactory(_videoDevice, _width, _height, _fps, _jpegQuality);
        _audioStreamer = _deps.AudioFactory(_settings.AudioDevice);
        _detectedQualities = DetectQualities(_videoDevice);
        if (_detectedQualities.Count == 0)
        {
            _detectedQualities.Add("640x480");
        }

        if (StartVideoStream())
        {
            Log.LogInformation("Hotplug: Video streaming started successfully");
            await NotifyVideoDeviceChangeAsync(true, detected);
        }
        else
        {
            Log.LogError("Hotplug: Failed to start video streaming");
            _videoDevice = string.Empty;
        }
    }

    private async Task HandleVideoDeviceRemovalAsync()
    {
        StopVideoStream();
        _videoDevice = string.Empty;
        _videoCapture = _deps.VideoFactory(string.Empty, _width, _height, _fps, _jpegQuality);
        _audioStreamer = _deps.AudioFactory(string.Empty);
        _detectedQualities = [];
        await NotifyVideoDeviceChangeAsync(false, string.Empty);
        Log.LogWarning("Video streaming stopped due to device removal");
    }

    private async Task NotifyVideoDeviceChangeAsync(bool available, string device)
    {
        if (available)
        {
            await WebSockets.SendDeviceStatusAsync(true, device, "Video device connected and streaming");
            Log.LogInformation("Video device connected: {Device}", device);
        }
        else
        {
            await WebSockets.SendDeviceStatusAsync(false, string.Empty, "Video device disconnected");
            Log.LogWarning("Video device disconnected");
        }
    }

    public void StopHotplugPolling()
    {
        _hotplug?.Cancel();
        _hotplug = null;
        Log.LogInformation("Stopped video device hotplug polling");
    }

    public void Cleanup()
    {
        Log.LogInformation("Shutting down and cleaning up KVM resources...");
        StopVideoStream();
        StopAudioStream();
        _massStorage?.Cleanup();
        _ch9329?.Dispose();
        _deps.Gadget.CleanupAllGadgets();
        Log.LogInformation("KVM shutdown cleanup complete.");
    }

    public void Dispose() => StopHotplugPolling();
}
