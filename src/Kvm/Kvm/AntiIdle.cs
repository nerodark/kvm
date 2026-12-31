using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm;

/// <summary>Mouse jiggler that runs only while no video/audio client is connected (port of anti_idle.cr).</summary>
public sealed class AntiIdle(KvmManager manager, TimeSpan interval) : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("AntiIdle");
    private CancellationTokenSource? _cts;

    public TimeSpan Interval => interval;

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token))
                {
                    if (!ClientConnected())
                    {
                        await JiggleAsync(cts.Token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        });
    }

    private bool ClientConnected() => manager.VideoCapture.ClientCount + manager.AudioStreamer.ClientCount > 0;

    private async Task JiggleAsync(CancellationToken token)
    {
        if (!manager.MouseEnabled)
        {
            return;
        }

        Log.LogInformation("Jiggling mouse to prevent idle");
        manager.SendMouseMove(1, 1);
        await Task.Delay(100, token);
        manager.SendMouseMove(-1, -1);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    public void Dispose() => Stop();
}
