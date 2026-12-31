using Kvm.Infrastructure;
using Kvm;
using Kvm.Video;
using Microsoft.Extensions.Logging;

namespace Kvm.Rdp;

/// <summary>
/// Decodes the MJPEG capture once for all RDP sessions and publishes the latest frame. It is driven by demand:
/// nothing is decoded while no session is connected, while every session is still busy (slow network), or when
/// the capture delivers the very same picture again (static screen). Without video it publishes a placeholder.
/// </summary>
public sealed class RdpFrameHub : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("rdp");

    private readonly KvmManager _manager;
    private readonly Func<byte[], YuvFrame?> _decode;
    private readonly JpegDecoder? _decoder;
    private readonly Lock _lock = new();
    private readonly Lock _decodeLock = new();
    private readonly SemaphoreSlim _demand = new(0, 1);
    private readonly List<Subscription> _subscriptions = [];
    private YuvFrame? _latest;
    private long _sequence;
    private CancellationTokenSource? _loop;
    private string? _placeholderText;

    public RdpFrameHub(KvmManager manager, Func<byte[], YuvFrame?>? decode = null)
    {
        _manager = manager;
        if (decode is null)
        {
            _decoder = new JpegDecoder();
            decode = _decoder.Decode;
        }

        _decode = decode;
    }

    /// <summary>
    /// Returns the latest frame if it is newer than <paramref name="lastSequence"/> (the caller must release it).
    /// Otherwise returns null and asks for a new one; the subscription callback fires when it is published.
    /// </summary>
    public YuvFrame? TryAcquire(long lastSequence)
    {
        lock (_lock)
        {
            if (_latest is { } latest && latest.Sequence > lastSequence)
            {
                return latest.AddReference();
            }
        }

        RequestNext();
        return null;
    }

    /// <summary>Lets the decoder prepare the next frame while the caller is still encoding the current one.</summary>
    public void RequestNext()
    {
        lock (_demand)
        {
            if (_demand.CurrentCount == 0)
            {
                _demand.Release();
            }
        }
    }

    /// <summary>Publishes a frame, taking over the caller's reference.</summary>
    public void Publish(YuvFrame frame)
    {
        Subscription[] subscriptions;
        lock (_lock)
        {
            frame.Sequence = ++_sequence;
            _latest?.Release();
            _latest = frame;
            subscriptions = [.. _subscriptions];
        }

        foreach (var subscription in subscriptions)
        {
            subscription.OnFrame();
        }
    }

    /// <summary>Starts receiving frames; <paramref name="onFrame"/> is called (and must not block) for each new one.</summary>
    public IDisposable Subscribe(Action onFrame)
    {
        var subscription = new Subscription(this, onFrame);
        lock (_lock)
        {
            _subscriptions.Add(subscription);
            if (_subscriptions.Count == 1)
            {
                // Whatever was published for a previous session is outdated.
                _latest?.Release();
                _latest = null;
                _placeholderText = null;
                _loop = new CancellationTokenSource();
                var token = _loop.Token;
                _ = Task.Run(() => RunAsync(token));
            }
        }

        return subscription;
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_lock)
        {
            if (_subscriptions.Remove(subscription) && _subscriptions.Count == 0)
            {
                _loop?.Cancel();
                _loop = null;
            }
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        byte[]? previous = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var capture = _manager.VideoCapture;
                var consumed = capture.Running && await capture.ConsumeFramesAsync(async (jpeg, _) =>
                {
                    if (previous is not null && jpeg.AsSpan().SequenceEqual(previous))
                    {
                        return;
                    }

                    if (!DecodeAndPublish(jpeg, token))
                    {
                        return;
                    }

                    previous = jpeg;
                    // The capture keeps replacing its pending frame meanwhile, so the next one is always recent.
                    await _demand.WaitAsync(token);
                }, token);

                if (!consumed && !token.IsCancellationRequested)
                {
                    previous = null;
                    PublishPlaceholder("NO VIDEO SIGNAL", token);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.LogError(ex, "RDP frame loop error");
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            }
        }
    }

    private bool DecodeAndPublish(byte[] jpeg, CancellationToken token)
    {
        lock (_decodeLock)
        {
            // A loop being cancelled can briefly overlap with a new one; the decoder is not thread-safe.
            if (token.IsCancellationRequested)
            {
                return false;
            }

            if (_decode(jpeg) is { } frame)
            {
                _placeholderText = null;
                Publish(frame);
                return true;
            }
        }

        if (_decoder is { Available: false })
        {
            PublishPlaceholder("LIBTURBOJPEG0 NOT INSTALLED", token);
        }

        return false;
    }

    private void PublishPlaceholder(string text, CancellationToken token)
    {
        var width = (int)Math.Max(64, _manager.Width);
        var height = (int)Math.Max(64, _manager.Height);
        lock (_lock)
        {
            if (token.IsCancellationRequested || (_placeholderText == text && _latest is { } latest && latest.Width == width && latest.Height == height))
            {
                return;
            }
        }

        _placeholderText = text;
        Publish(PlaceholderImage.Create(width, height, text));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _loop?.Cancel();
            _loop = null;
        }

        lock (_decodeLock)
        {
            _decoder?.Dispose();
        }
    }

    private sealed class Subscription(RdpFrameHub hub, Action onFrame) : IDisposable
    {
        public void OnFrame() => onFrame();

        public void Dispose() => hub.Unsubscribe(this);
    }
}
