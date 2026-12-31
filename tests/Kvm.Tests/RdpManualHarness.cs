using Kvm.Infrastructure;
using Kvm;
using Kvm.Rdp;
using Kvm.Video;
using Microsoft.Extensions.Logging;

namespace Kvm.Tests;

/// <summary>
/// Hosts the RDP server with an animated test pattern and fake HID backends for manual testing with a real
/// client (mstsc, FreeRDP). Runs only when KVM_RDP_MANUAL is set; KVM_RDP_MANUAL_SECONDS controls the duration.
/// </summary>
public class RdpManualHarness
{
    [Fact]
    public async Task ServeTestPatternForManualClient()
    {
        if (Environment.GetEnvironmentVariable("KVM_RDP_MANUAL") is not { } port)
        {
            return;
        }

        var logPath = Environment.GetEnvironmentVariable("KVM_RDP_MANUAL_LOG") ?? Path.Combine(Path.GetTempPath(), "kvm-rdp-manual.log");
        using var loggerFactory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(new FileLoggerProvider(logPath)));
        KvmLog.Factory = loggerFactory;
        try
        {
            using var fx = new ManagerFixture(otg: true, settings: new KvmSettings { Width = 1024, Height = 768 });
            using var hub = new RdpFrameHub(fx.Manager, _ => null);
            using var server = new RdpServer(fx.Manager, new RdpServerOptions
            {
                Bind = "127.0.0.2",
                Port = int.Parse(port),
                User = Environment.GetEnvironmentVariable("KVM_RDP_MANUAL_USER"),
                Password = Environment.GetEnvironmentVariable("KVM_RDP_MANUAL_PASSWORD"),
                CertificatePath = Path.Combine(Path.GetTempPath(), "kvm-rdp-manual.pfx"),
            }, hub);
            Assert.True(server.Start());

            var seconds = int.Parse(Environment.GetEnvironmentVariable("KVM_RDP_MANUAL_SECONDS") ?? "60");
            var end = DateTime.UtcNow.AddSeconds(seconds);
            var tick = 0;
            var reported = 0;
            while (DateTime.UtcNow < end)
            {
                hub.Publish(Pattern(1024, 768, tick++));
                for (; reported < fx.Hid.Writes.Count; reported++)
                {
                    KvmLog.For("harness").LogInformation("HID {Path}: {Report}", fx.Hid.Writes[reported].Path, Convert.ToHexString(fx.Hid.Writes[reported].Data));
                }

                await Task.Delay(100);
            }
        }
        finally
        {
            KvmLog.Factory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        }
    }

    /// <summary>Colour bars, a gradient and a moving white square.</summary>
    private static YuvFrame Pattern(int width, int height, int tick)
    {
        (byte Y, byte Cb, byte Cr)[] bars = [(255, 128, 128), (226, 0, 149), (179, 171, 0), (150, 43, 21), (105, 212, 235), (76, 85, 255), (29, 255, 107), (0, 128, 128)];
        var frame = YuvFrame.Rent(width, height, 1, 1);
        var squareX = tick * 8 % (width - 100);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var bar = y < height / 2 ? bars[x * bars.Length / width] : ((byte)(x * 255 / width), (byte)128, (byte)128);
                var inSquare = y >= height / 2 + 50 && y < height / 2 + 150 && x >= squareX && x < squareX + 100;
                frame.Y[y * frame.Stride + x] = inSquare ? (byte)255 : bar.Item1;
                frame.Cb[y / 2 * frame.ChromaStride + x / 2] = bar.Item2;
                frame.Cr[y / 2 * frame.ChromaStride + x / 2] = bar.Item3;
            }
        }

        frame.ReplicateEdges();
        return frame;
    }

    private sealed class FileLoggerProvider(string path) : ILoggerProvider
    {
        private readonly Lock _lock = new();

        public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (provider._lock)
                {
                    File.AppendAllText(provider.Path, $"{DateTime.Now:HH:mm:ss.fff} {logLevel} {category}: {formatter(state, exception)}{(exception is null ? "" : " " + exception)}{Environment.NewLine}");
                }
            }
        }

        private string Path => path;
    }
}
