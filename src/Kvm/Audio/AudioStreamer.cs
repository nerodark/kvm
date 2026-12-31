using System.Diagnostics;
using System.Threading.Channels;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Audio;

public interface IAudioStreamer
{
    bool Running { get; }
    int ClientCount { get; }
    void StartStreaming();
    void StopStreaming();

    /// <summary>Streams an Ogg/Opus bitstream to <paramref name="output"/> until cancelled or capture stops.</summary>
    Task StreamToAsync(Stream output, CancellationToken cancellationToken);

    /// <summary>Delivers raw PCM blocks (s16le, 48 kHz stereo, 20 ms) until cancelled or capture stops.</summary>
    Task ConsumePcmAsync(Func<byte[], CancellationToken, ValueTask> onBlock, CancellationToken cancellationToken);
}

/// <summary>ALSA capture → Opus encoding → per-client Ogg muxing (port of audio_streamer.cr).</summary>
public sealed class AudioStreamer(string audioDevice, int sampleRate = 48000, int channels = 2, int frameSize = 960) : IAudioStreamer
{
    private static readonly ILogger Log = KvmLog.For("AudioStreamer");

    // _clientsLock also guards _running/_thread/_stop: registering a client, starting the capture
    // thread and the thread's final teardown are serialized, so a client is either served by a
    // running loop or completed when that loop ends - never left waiting on an orphaned channel.
    private readonly Lock _clientsLock = new();
    private readonly List<Channel<(byte[] Packet, long Granule)>> _clients = [];
    private readonly List<Channel<byte[]>> _pcmClients = [];
    private volatile bool _running;
    private Thread? _thread;
    private CancellationTokenSource? _stop;
    private bool _warned;

    public string AudioDevice => audioDevice;

    public bool Running => _running;

    public int ClientCount
    {
        get
        {
            lock (_clientsLock)
            {
                return _clients.Count + _pcmClients.Count;
            }
        }
    }

    public void StartStreaming()
    {
        lock (_clientsLock)
        {
            StartStreamingLocked();
        }
    }

    private void StartStreamingLocked()
    {
        if (string.IsNullOrEmpty(audioDevice))
        {
            if (!_warned)
            {
                Log.LogWarning("Audio device is empty - audio streaming disabled");
                _warned = true;
            }

            return;
        }

        if (_running)
        {
            return;
        }

        _running = true;
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _thread = new Thread(() => CaptureLoop(token)) { IsBackground = true, Name = "kvm-audio-capture" };
        _thread.Start();
    }

    public void StopStreaming()
    {
        Thread? thread;
        lock (_clientsLock)
        {
            if (!_running)
            {
                return;
            }

            _stop?.Cancel();
            thread = _thread;
            _thread = null;
        }

        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join();
        }
    }

    private void CaptureLoop(CancellationToken token)
    {
        AlsaPcmCapture? pcm = null;
        OpusEncoder? encoder = null;
        try
        {
            Log.LogInformation("[AUDIO] Initializing ALSA PCM capture: device={Device}, channels={Channels}, rate={Rate}", audioDevice, channels, sampleRate);
            pcm = new AlsaPcmCapture(audioDevice, channels, sampleRate);
            Log.LogInformation("[AUDIO] ALSA PCM capture initialized successfully.");
            var pcmBuffer = new byte[frameSize * channels * 2];
            long granule = 0;
            var chunkDuration = TimeSpan.FromSeconds((double)frameSize / sampleRate);
            Log.LogInformation("[AUDIO] Entering main audio streaming loop (pub/sub).");
            while (!token.IsCancellationRequested)
            {
                var loopStart = Stopwatch.GetTimestamp();
                var frames = pcm.Read(pcmBuffer, frameSize);
                if (frames <= 0)
                {
                    Log.LogWarning("[AUDIO] PCM read failed or stream ended. Stopping audio stream.");
                    break;
                }

                granule += frames;
                bool encode;
                lock (_clientsLock)
                {
                    encode = _clients.Count > 0;
                    if (_pcmClients.Count > 0)
                    {
                        var block = pcmBuffer.AsSpan(0, frames * channels * 2).ToArray();
                        foreach (var client in _pcmClients)
                        {
                            client.Writer.TryWrite(block);
                        }
                    }
                }

                // Opus is only needed by web clients: RDP sessions take the PCM as is.
                byte[] opus = [];
                if (encode)
                {
                    encoder ??= new OpusEncoder(sampleRate, frameSize, channels);
                    opus = encoder.Encode(pcmBuffer);
                    if (opus.Length == 0)
                    {
                        Log.LogError("[AUDIO] Opus encoding failed. Stopping audio stream.");
                        break;
                    }
                }

                lock (_clientsLock)
                {
                    if (opus.Length > 0)
                    {
                        foreach (var client in _clients)
                        {
                            if (!client.Writer.TryWrite((opus, granule)))
                            {
                                Log.LogDebug("[AUDIO] Skipping audio packet for slow client");
                            }
                        }
                    }
                }

                var sleep = chunkDuration - Stopwatch.GetElapsedTime(loopStart);
                if (sleep > TimeSpan.Zero)
                {
                    token.WaitHandle.WaitOne(sleep);
                }
            }
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "[AUDIO] Ogg/Opus streaming error: {Message}", ex.Message);
        }
        finally
        {
            Log.LogInformation("[AUDIO] Cleaning up audio resources...");
            encoder?.Dispose();
            pcm?.Dispose();
            Log.LogInformation("[AUDIO] Audio streaming loop finished.");
            lock (_clientsLock)
            {
                _running = false;
                foreach (var client in _clients)
                {
                    client.Writer.TryComplete();
                }

                _clients.Clear();
                foreach (var client in _pcmClients)
                {
                    client.Writer.TryComplete();
                }

                _pcmClients.Clear();
            }
        }
    }

    public async Task StreamToAsync(Stream output, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<(byte[] Packet, long Granule)>(new BoundedChannelOptions(5)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        lock (_clientsLock)
        {
            // Register before starting, so a capture loop that fails immediately still completes this client.
            _clients.Add(channel);
            StartStreamingLocked();
        }

        Log.LogInformation("Audio client connected. Total clients: {Count}", ClientCount);
        try
        {
            // Each client gets its own muxer (own serial number and headers).
            var buffer = new MemoryStream();
            var muxer = new OggOpusMuxer(buffer, Random.Shared.Next(), sampleRate, channels);
            await FlushAsync(buffer, output, cancellationToken);
            await foreach (var (packet, granule) in channel.Reader.ReadAllAsync(cancellationToken))
            {
                muxer.WritePacket(packet, granule);
                await FlushAsync(buffer, output, cancellationToken);
            }

            Log.LogInformation("Audio client channel closed.");
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Audio client streaming error");
        }
        finally
        {
            lock (_clientsLock)
            {
                _clients.Remove(channel);
            }

            channel.Writer.TryComplete();
            Log.LogInformation("Audio client disconnected. Total clients: {Count}", ClientCount);
        }
    }

    public async Task ConsumePcmAsync(Func<byte[], CancellationToken, ValueTask> onBlock, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(5) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        lock (_clientsLock)
        {
            _pcmClients.Add(channel);
            StartStreamingLocked();
            if (!_running)
            {
                // Audio is disabled: nothing will ever be captured.
                _pcmClients.Remove(channel);
                return;
            }
        }

        Log.LogInformation("PCM audio client connected. Total clients: {Count}", ClientCount);
        try
        {
            await foreach (var block in channel.Reader.ReadAllAsync(cancellationToken))
            {
                await onBlock(block, cancellationToken);
            }
        }
        finally
        {
            lock (_clientsLock)
            {
                _pcmClients.Remove(channel);
            }

            Log.LogInformation("PCM audio client disconnected. Total clients: {Count}", ClientCount);
        }
    }

    private static async Task FlushAsync(MemoryStream buffer, Stream output, CancellationToken cancellationToken)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        await output.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), cancellationToken);
        await output.FlushAsync(cancellationToken);
        buffer.SetLength(0);
    }
}
