using System.Text;
using Kvm.Audio;
using Kvm.Video;

namespace Kvm.Tests;

public class StreamingTests
{
    [Fact]
    public async Task AudioClientIsReleasedWhenCaptureCannotStart()
    {
        // No ALSA library/device here: the capture thread fails right away and must complete the client.
        var streamer = new AudioStreamer("kvm-test-missing-device");
        var output = new MemoryStream();

        var streaming = streamer.StreamToAsync(output, CancellationToken.None);

        Assert.Same(streaming, await Task.WhenAny(streaming, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal("OggS", Encoding.ASCII.GetString(output.ToArray(), 0, 4));
        Assert.False(streamer.Running);
        Assert.Equal(0, streamer.ClientCount);
    }

    [Fact]
    public async Task VideoClientIsRejectedWhenCaptureIsNotRunning()
    {
        var capture = new VideoCapture(string.Empty);

        Assert.False(await capture.StreamToAsync(Stream.Null, CancellationToken.None));
        Assert.Equal(0, capture.ClientCount);
    }
}
