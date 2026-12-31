using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Video;

public sealed record VideoDeviceStatus(string Device, string Card, string Driver, string Format, uint Width, uint Height);

/// <summary>Video source abstraction used by the KVM manager (allows testing without V4L2 hardware).</summary>
public interface IVideoCapture
{
    bool Running { get; }
    string DevicePath { get; }
    double ActualFps { get; }
    int ClientCount { get; }
    bool DeviceAvailable { get; }
    bool StartStreaming();
    void StopStreaming();
    void SetFps(int fps);
    void SetJpegQuality(int quality);
    VideoDeviceStatus? DeviceInfo();
    bool RedetectAndSwitchDevice();

    /// <summary>Writes frames as multipart/x-mixed-replace parts until cancelled or capture stops; false if not running.</summary>
    Task<bool> StreamToAsync(Stream output, CancellationToken cancellationToken);

    /// <summary>
    /// Delivers raw MJPEG frames to <paramref name="onFrame"/> until cancelled or capture stops; false if not running.
    /// Frames arriving while the callback is busy replace each other, so it always gets the most recent one.
    /// </summary>
    Task<bool> ConsumeFramesAsync(Func<byte[], CancellationToken, ValueTask> onFrame, CancellationToken cancellationToken);
}

/// <summary>V4L2 MJPEG capture with a fan-out to HTTP clients (port of video_capture.cr).</summary>
public sealed class VideoCapture : IVideoCapture
{
    private static readonly ILogger Log = KvmLog.For("V4crVideoCapture");
    private static readonly byte[] Boundary = "--mjpegboundary"u8.ToArray();

    private readonly Lock _deviceLock = new();
    private readonly Lock _clientsLock = new();
    private readonly List<Channel<byte[]>> _clients = [];
    private V4l2Device? _device;
    private uint _width;
    private uint _height;
    private int _fps;
    private int _jpegQuality;
    private volatile int _quality = 100;
    private volatile bool _running;
    private Thread? _thread;
    private CancellationTokenSource? _stop;
    private double _actualFps;

    public VideoCapture(string devicePath, uint width = 640, uint height = 480, int fps = 30, int jpegQuality = 100)
    {
        DevicePath = devicePath;
        _width = width;
        _height = height;
        _fps = fps;
        _jpegQuality = jpegQuality;
        if (string.IsNullOrEmpty(devicePath))
        {
            Log.LogWarning("Video device path is empty - video capture disabled");
        }
    }

    public string DevicePath { get; private set; }

    public bool Running => _running;

    public double ActualFps => Volatile.Read(ref _actualFps);

    public int ClientCount
    {
        get
        {
            lock (_clientsLock)
            {
                return _clients.Count;
            }
        }
    }

    private bool DeviceOpen => _device?.IsOpen == true;

    public bool DeviceAvailable => !string.IsNullOrEmpty(DevicePath) && File.Exists(DevicePath) && DeviceOpen;

    public void SetFps(int fps)
    {
        _fps = fps;
        lock (_deviceLock)
        {
            if (_device is { IsOpen: true } device)
            {
                try
                {
                    device.SetFramerate((uint)fps);
                    Log.LogInformation("Set device FPS to {Fps}", fps);
                }
                catch (Exception ex)
                {
                    Log.LogWarning("Failed to set device FPS to {Fps}: {Message}", fps, ex.Message);
                }
            }
        }
    }

    public void SetJpegQuality(int quality)
    {
        _jpegQuality = quality;
        lock (_deviceLock)
        {
            if (_device is { IsOpen: true } device)
            {
                try
                {
                    device.SetJpegQuality(quality);
                    Log.LogInformation("Set device JPEG quality to {Quality}", quality);
                    _quality = quality;
                }
                catch (Exception ex)
                {
                    Log.LogWarning("Failed to set device JPEG quality to {Quality}: {Message}. Assuming 100% quality and skipping re-encoding.", quality, ex.Message);
                    _quality = 100;
                }
            }
            else
            {
                _quality = quality;
            }
        }
    }

    private bool InitializeDevice()
    {
        if (string.IsNullOrEmpty(DevicePath) || !File.Exists(DevicePath))
        {
            return false;
        }

        try
        {
            Cleanup();
            V4l2Device device;
            lock (_deviceLock)
            {
                device = new V4l2Device(DevicePath);
                _device = device;
                device.Open();
            }

            var capability = device.QueryCapability();
            if (!capability.VideoCapture)
            {
                Log.LogError("Device {Device} does not support video capture", DevicePath);
                return false;
            }

            try
            {
                var fmt = device.SetFormat(_width, _height, V4l2.PixFmtMjpg);
                _width = fmt.Width != 0 ? fmt.Width : _width;
                _height = fmt.Height != 0 ? fmt.Height : _height;
                Log.LogInformation("Device {Device} configured for MJPEG {Width}x{Height} (actual format: {Format})", DevicePath, fmt.Width, fmt.Height, fmt.FormatName);
                SetFps(_fps);
                SetJpegQuality(_jpegQuality);
                return true;
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to set MJPEG format or device parameters: {Message}", ex.Message);
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to initialize device {Device}: {Message}", DevicePath, ex.Message);
            return false;
        }
    }

    private void StartDeviceStreaming(V4l2Device device)
    {
        lock (_deviceLock)
        {
            device.RequestBuffers(4);
            device.QueueAllBuffers();
            device.StartStreaming();
        }
    }

    public bool StartStreaming()
    {
        if (_running || !InitializeDevice() || _device is not { } device)
        {
            return false;
        }

        try
        {
            StartDeviceStreaming(device);
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            lock (_clientsLock)
            {
                _running = true;
            }

            _thread = new Thread(() => CaptureLoop(token)) { IsBackground = true, Name = "kvm-video-capture" };
            _thread.Start();
            Log.LogInformation("V4L2 video streaming started on {Device}", DevicePath);
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to start streaming: {Message}", ex.Message);
            Cleanup();
            return false;
        }
    }

    public void StopStreaming()
    {
        if (!_running)
        {
            // The capture loop may have ended on its own (fatal errors); still release the device.
            Cleanup();
            return;
        }

        _stop?.Cancel();
        if (_thread is { } thread && thread != Thread.CurrentThread)
        {
            thread.Join();
        }

        _thread = null;
        Cleanup();
        Log.LogInformation("V4L2 video streaming stopped");
    }

    public VideoDeviceStatus? DeviceInfo()
    {
        lock (_deviceLock)
        {
            if (_device is not { IsOpen: true } device)
            {
                return null;
            }

            try
            {
                var capability = device.QueryCapability();
                var format = device.GetFormat();
                return new VideoDeviceStatus(DevicePath, capability.Card, capability.Driver, format.FormatName, format.Width, format.Height);
            }
            catch (Exception ex)
            {
                Log.LogDebug("Failed to query device info: {Message}", ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// Streams frames until cancelled or capture stops. Returns false without writing anything when
    /// capture is not running (it may stop between the caller's check and the registration).
    /// </summary>
    public Task<bool> StreamToAsync(Stream output, CancellationToken cancellationToken) =>
        ConsumeFramesAsync((frame, token) => new ValueTask(WriteFrameAsync(output, frame, token)), "MJPEG", new BoundedChannelOptions(5)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        }, cancellationToken);

    public Task<bool> ConsumeFramesAsync(Func<byte[], CancellationToken, ValueTask> onFrame, CancellationToken cancellationToken) =>
        ConsumeFramesAsync(onFrame, "Frame", new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        }, cancellationToken);

    private async Task<bool> ConsumeFramesAsync(Func<byte[], CancellationToken, ValueTask> onFrame, string kind, BoundedChannelOptions queue, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<byte[]>(queue);
        lock (_clientsLock)
        {
            if (!_running)
            {
                return false;
            }

            _clients.Add(channel);
        }

        Log.LogInformation("{Kind} client connected. Total clients: {Count}", kind, ClientCount);
        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken))
            {
                await onFrame(frame, cancellationToken);
            }

            Log.LogInformation("{Kind} client channel closed.", kind);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "{Kind} client streaming error", kind);
        }
        finally
        {
            lock (_clientsLock)
            {
                _clients.Remove(channel);
            }

            channel.Writer.TryComplete();
            Log.LogInformation("{Kind} client disconnected. Total clients: {Count}", kind, ClientCount);
        }

        return true;
    }

    /// <summary>Writes one multipart part exactly as the Crystal server did.</summary>
    public static async Task WriteFrameAsync(Stream output, byte[] frame, CancellationToken cancellationToken)
    {
        var header = Encoding.ASCII.GetBytes($"\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n");
        await output.WriteAsync(Boundary, cancellationToken);
        await output.WriteAsync(header, cancellationToken);
        await output.WriteAsync(frame, cancellationToken);
        await output.WriteAsync("\r\n"u8.ToArray(), cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    public bool RedetectAndSwitchDevice()
    {
        Log.LogWarning("Current video device {Device} is no longer available, attempting re-detection...", DevicePath);
        Cleanup();
        for (var i = 0; i <= 9; i++)
        {
            var candidate = $"/dev/video{i}";
            if (!File.Exists(candidate) || candidate == DevicePath)
            {
                continue;
            }

            Log.LogInformation("Testing video device {Device}...", candidate);
            if (TestDeviceCompatibility(candidate))
            {
                Log.LogInformation("Successfully switched from {Old} to {New}", DevicePath, candidate);
                DevicePath = candidate;
                return true;
            }
        }

        Log.LogError("No alternative video devices found that are compatible");
        return false;
    }

    private bool TestDeviceCompatibility(string devicePath)
    {
        try
        {
            using var test = new V4l2Device(devicePath);
            test.Open();
            if (!test.QueryCapability().VideoCapture)
            {
                return false;
            }

            test.SetFormat(_width, _height, V4l2.PixFmtMjpg);
            Log.LogDebug("Device {Device} is compatible", devicePath);
            return true;
        }
        catch (Exception ex)
        {
            Log.LogDebug("Device {Device} is not compatible: {Message}", devicePath, ex.Message);
            return false;
        }
    }

    /// <summary>Checks the SOI/EOI markers and minimum size used by the Crystal implementation.</summary>
    public static bool IsValidJpeg(ReadOnlySpan<byte> data) =>
        data.Length > 1000 && data[0] == 0xFF && data[1] == 0xD8 && data[^2] == 0xFF && data[^1] == 0xD9;

    private void BroadcastFrame(byte[] frame)
    {
        lock (_clientsLock)
        {
            foreach (var client in _clients)
            {
                if (!client.Writer.TryWrite(frame))
                {
                    Log.LogDebug("[VIDEO] Skipping video frame for slow client");
                }
            }
        }
    }

    private void CaptureLoop(CancellationToken token)
    {
        using var recoder = new JpegRecoder();
        var consecutiveErrors = 0;
        var lastDeviceCheck = Stopwatch.GetTimestamp();
        var lastFpsTime = Stopwatch.GetTimestamp();
        var frameCount = 0;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var device = _device ?? throw new V4l2Exception("Device not open");
                byte[]? frame = null;
                uint index;
                lock (_deviceLock)
                {
                    (index, var bytesUsed) = device.DequeueBuffer();
                    var data = device.BufferData(index, bytesUsed);
                    if (IsValidJpeg(data))
                    {
                        frame = data.ToArray();
                    }
                    else
                    {
                        Log.LogDebug("Skipping invalid JPEG frame (size: {Size})", data.Length);
                    }

                    device.QueueBuffer(index);
                }

                if (frame is not null)
                {
                    BroadcastFrame(recoder.Reencode(frame, _quality));
                    frameCount++;
                    consecutiveErrors = 0;
                }

                var elapsed = Stopwatch.GetElapsedTime(lastFpsTime);
                if (elapsed >= TimeSpan.FromSeconds(1))
                {
                    Volatile.Write(ref _actualFps, frameCount / elapsed.TotalSeconds);
                    frameCount = 0;
                    lastFpsTime = Stopwatch.GetTimestamp();
                }
            }
            catch (V4l2Exception ex)
            {
                consecutiveErrors++;
                Log.LogError(ex, "V4L2 error in streaming loop (error #{Count})", consecutiveErrors);
                if (consecutiveErrors >= 3 && Stopwatch.GetElapsedTime(lastDeviceCheck) >= TimeSpan.FromSeconds(5))
                {
                    lastDeviceCheck = Stopwatch.GetTimestamp();
                    if (!DeviceAvailable)
                    {
                        Log.LogWarning("Video device appears to be unavailable, attempting re-detection...");
                        if (RedetectAndSwitchDevice())
                        {
                            Log.LogInformation("Successfully switched to new video device, restarting streaming...");
                            if (InitializeDevice() && _device is { } newDevice)
                            {
                                try
                                {
                                    StartDeviceStreaming(newDevice);
                                    consecutiveErrors = 0;
                                    Log.LogInformation("Streaming restarted successfully with new device");
                                    continue;
                                }
                                catch (Exception restartEx)
                                {
                                    Log.LogError("Failed to restart streaming with new device: {Message}", restartEx.Message);
                                }
                            }
                        }
                        else
                        {
                            Log.LogError("Failed to find alternative video device, stopping streaming");
                            break;
                        }
                    }
                }

                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
            catch (Exception ex)
            {
                Log.LogError(ex, "Unknown error in streaming loop");
                if (++consecutiveErrors >= 10)
                {
                    Log.LogError("Too many consecutive errors, stopping streaming loop");
                    break;
                }

                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
        }

        Log.LogInformation("Streaming loop stopped.");
        lock (_clientsLock)
        {
            // Cleared under the same lock used by StreamToAsync so no client can register after this point.
            _running = false;
            foreach (var client in _clients)
            {
                client.Writer.TryComplete();
            }

            _clients.Clear();
        }
    }

    private void Cleanup()
    {
        lock (_deviceLock)
        {
            if (_device is { IsOpen: true } device)
            {
                try
                {
                    device.StopStreaming();
                }
                catch
                {
                    // Ignore: the device may not be streaming or may have disappeared.
                }

                device.Close();
            }
        }
    }
}
