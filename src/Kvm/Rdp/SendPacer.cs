using System.Diagnostics;
using System.Net.Sockets;
using Kvm.Native;

namespace Kvm.Rdp;

/// <summary>
/// Keeps latency low on slow links: a new frame is only prepared once the kernel has handed the previous one to the
/// network, so frames are skipped instead of queued. Also adapts the quality of moving pictures to the throughput.
/// (RDP frame acknowledgements cannot be used for this: mstsc never sends any for RemoteFX Image.)
/// </summary>
public sealed class SendPacer(Socket socket)
{
    private const nuint SiocOutqNsd = 0x894B; // bytes in the send queue not sent yet

    /// <summary>Unsent bytes below which the link is considered ready for another frame.</summary>
    private const int ReadyThreshold = 16 * 1024;

    private const double SlowMs = 50;
    private const double FastMs = 15;

    private double _averageMs;

    /// <summary>True when the link does not keep up with full-rate video.</summary>
    public bool Slow { get; private set; }

    /// <summary>Smoothed time needed to push a frame to the network.</summary>
    public double AverageMs => _averageMs;

    public TileQuality MotionQuality => Slow ? TileQuality.Coarse : TileQuality.Standard;

    /// <summary>Waits until the data written since <paramref name="started"/> has left, and records how long it took.</summary>
    public async Task WaitUntilSentAsync(long started, CancellationToken token)
    {
        while (UnsentBytes() > ReadyThreshold)
        {
            await Task.Delay(2, token);
        }

        Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    internal void Record(double elapsedMs)
    {
        _averageMs = _averageMs * 0.8 + elapsedMs * 0.2;
        Slow = _averageMs > SlowMs || (Slow && _averageMs > FastMs);
    }

    private unsafe int UnsentBytes()
    {
        if (!OperatingSystem.IsLinux())
        {
            return 0; // development only: writes block once the send buffer is full
        }

        var unsent = 0;
        return Libc.Ioctl((int)socket.Handle, SiocOutqNsd, &unsent) == 0 ? unsent : 0;
    }
}
