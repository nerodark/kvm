using System.Runtime.InteropServices;

namespace Kvm.Audio;

/// <summary>libopus encoder (OPUS_APPLICATION_AUDIO), equivalent to the krthr/opus Crystal shard.</summary>
public sealed unsafe partial class OpusEncoder : IDisposable
{
    private const int OpusApplicationAudio = 2049;

    private readonly int _frameSize;
    private readonly int _channels;
    private readonly byte[] _output;
    private nint _encoder;

    [LibraryImport("opus", EntryPoint = "opus_encoder_create")]
    private static partial nint OpusEncoderCreate(int sampleRate, int channels, int application, int* error);

    [LibraryImport("opus", EntryPoint = "opus_encoder_destroy")]
    private static partial void OpusEncoderDestroy(nint encoder);

    [LibraryImport("opus", EntryPoint = "opus_encode")]
    private static partial int OpusEncode(nint encoder, short* pcm, int frameSize, byte* data, int maxDataBytes);

    public OpusEncoder(int sampleRate, int frameSize, int channels)
    {
        _frameSize = frameSize;
        _channels = channels;
        _output = new byte[InputLength];
        int error;
        _encoder = OpusEncoderCreate(sampleRate, channels, OpusApplicationAudio, &error);
        if (error != 0 || _encoder == 0)
        {
            throw new InvalidOperationException($"Failed to create Opus encoder. Error code: {error}");
        }
    }

    /// <summary>Expected PCM input size in bytes (s16le interleaved).</summary>
    public int InputLength => _frameSize * _channels * sizeof(short);

    public byte[] Encode(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length != InputLength)
        {
            throw new ArgumentException($"Unexpected slice size! (Expected {InputLength}, got {pcm.Length} bytes)", nameof(pcm));
        }

        int length;
        fixed (byte* input = pcm)
        fixed (byte* output = _output)
        {
            length = OpusEncode(_encoder, (short*)input, _frameSize, output, _output.Length);
        }

        return length > 0 ? _output.AsSpan(0, length).ToArray() : [];
    }

    public void Dispose()
    {
        if (_encoder != 0)
        {
            OpusEncoderDestroy(_encoder);
            _encoder = 0;
        }
    }
}
