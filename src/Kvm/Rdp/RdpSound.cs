using System.Diagnostics;
using Kvm.Infrastructure;
using Kvm;
using Microsoft.Extensions.Logging;

namespace Kvm.Rdp;

/// <summary>
/// Audio output over the "rdpsnd" static virtual channel (MS-RDPEA): 48 kHz stereo PCM, sent as captured.
/// When the client falls behind, audio is dropped rather than queued, so that it stays in sync with the video.
/// </summary>
public sealed class RdpSound(KvmManager manager, ushort channelId, Func<byte[], CancellationToken, Task> sendAsync, string peer)
{
    private const byte SndWave = 0x02;
    private const byte SndWaveConfirm = 0x05;
    private const byte SndFormats = 0x07;
    private const byte SndWave2 = 0x0D;

    private const int Channels = 2;
    private const int SampleRate = 48000;
    private const int BitsPerSample = 16;

    /// <summary>Blocks (20 ms each) the client may have queued before new ones are dropped.</summary>
    private const int MaxPendingBlocks = 15;

    /// <summary>Silent blocks still sent before pausing, so that sounds are not cut short.</summary>
    private const int TrailingSilence = 10;

    private static readonly ILogger Log = KvmLog.For("rdp");

    private readonly VirtualChannelAssembler _assembler = new();
    private Task? _streaming;
    private int _format = -1;
    private int _clientVersion;
    private byte _block;
    private volatile int _confirmed = -1;
    private long _lastConfirm;

    /// <summary>Announces the audio formats; the client answers with those it supports.</summary>
    public Task StartAsync(CancellationToken token)
    {
        var body = new ByteWriter();
        body.U32(0).U32(0).U32(0).U16(0).U16(1).U8(0).U16(8).U8(0); // flags, volume, pitch, UDP port, format count, block, version, pad
        body.U16(1).U16(Channels).U32(SampleRate).U32(SampleRate * Channels * BitsPerSample / 8) // WAVE_FORMAT_PCM
            .U16(Channels * BitsPerSample / 8).U16(BitsPerSample).U16(0);
        return SendAsync(SndFormats, body.Length, body.Span, token);
    }

    public void Receive(ReadOnlySpan<byte> channelData, CancellationToken token)
    {
        if (_assembler.Append(channelData) is not { } pdu)
        {
            return;
        }

        var r = new ByteReader(pdu);
        var type = r.U8();
        r.Skip(3);
        switch (type)
        {
            case SndFormats when _streaming is null:
                ParseFormats(ref r);
                if (_format < 0)
                {
                    Log.LogInformation("RDP client {Peer} does not support PCM audio: sound disabled", peer);
                    return;
                }

                Log.LogInformation("RDP audio enabled for {Peer}", peer);
                _streaming = Task.Run(() => StreamAsync(token), token);
                break;
            case SndWaveConfirm:
                r.U16(); // timestamp
                if (_confirmed < 0)
                {
                    Log.LogDebug("RDP client {Peer} is playing audio", peer);
                }

                Volatile.Write(ref _lastConfirm, Stopwatch.GetTimestamp());
                _confirmed = r.U8();
                break;
        }
    }

    private void ParseFormats(ref ByteReader r)
    {
        r.Skip(14); // flags, volume, pitch, port
        var count = r.U16();
        r.U8();
        _clientVersion = r.U16();
        r.U8();
        for (var i = 0; i < count; i++)
        {
            var tag = r.U16();
            var channels = r.U16();
            var rate = r.U32();
            r.Skip(6);
            var bits = r.U16();
            r.Skip(r.U16());
            if (_format < 0 && tag == 1 && channels == Channels && rate == SampleRate && bits == BitsPerSample)
            {
                _format = i;
            }
        }
    }

    private async Task StreamAsync(CancellationToken token)
    {
        var silentBlocks = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Returns when the capture fails or stops (no device, video unplugged...): try again later.
                await manager.AudioStreamer.ConsumePcmAsync(async (pcm, _) =>
                {
                    silentBlocks = pcm.AsSpan().ContainsAnyExcept((byte)0) ? 0 : silentBlocks + 1;
                    if (silentBlocks <= TrailingSilence && !ClientIsBehind())
                    {
                        await SendWaveAsync(pcm, token);
                    }
                }, token);
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The session ended.
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "RDP audio error ({Peer})", peer);
        }
    }

    private bool ClientIsBehind()
    {
        if (_confirmed < 0)
        {
            return false;
        }

        // Do not mute forever a client that stopped confirming.
        return (byte)(_block - 1 - _confirmed) >= MaxPendingBlocks &&
               Stopwatch.GetElapsedTime(Volatile.Read(ref _lastConfirm)) < TimeSpan.FromSeconds(2);
    }

    private async Task SendWaveAsync(byte[] pcm, CancellationToken token)
    {
        var timestamp = (uint)Environment.TickCount64;
        var block = _block++;
        var body = new ByteWriter(pcm.Length + 16);
        body.U16((ushort)timestamp).U16(_format).U8(block).Zeros(3);
        if (_clientVersion >= 8)
        {
            body.U32(timestamp).Bytes(pcm);
            await SendAsync(SndWave2, body.Length, body.Span, token);
            return;
        }

        // Older clients: WaveInfo carries the first 4 bytes of the data, a second PDU the rest after 4 bytes of padding.
        body.Bytes(pcm.AsSpan(0, 4));
        var rest = new ByteWriter(pcm.Length);
        rest.U32(0).Bytes(pcm.AsSpan(4));
        var data = new ByteWriter(pcm.Length + 128);
        VirtualChannel.Write(data, Header(SndWave, pcm.Length + 8, body.Span));
        VirtualChannel.Write(data, rest.Span);
        await sendAsync(data.ToArray(), token);
    }

    private static ReadOnlySpan<byte> Header(byte type, int bodySize, ReadOnlySpan<byte> body) =>
        new ByteWriter(body.Length + 4).U8(type).U8(0).U16(bodySize).Bytes(body).Span;

    private Task SendAsync(byte type, int bodySize, ReadOnlySpan<byte> body, CancellationToken token)
    {
        var data = new ByteWriter(body.Length + 128);
        VirtualChannel.Write(data, Header(type, bodySize, body));
        return sendAsync(data.ToArray(), token);
    }

    private VirtualChannelWriter VirtualChannel => new(channelId);
}

/// <summary>Splits a virtual channel message into chunks (MS-RDPBCGR 3.1.5.2.1).</summary>
public readonly struct VirtualChannelWriter(ushort channelId)
{
    public const int ChunkLength = 1600;
    public const uint FlagFirst = 0x01;
    public const uint FlagLast = 0x02;

    public void Write(ByteWriter output, ReadOnlySpan<byte> message)
    {
        for (var offset = 0; offset < message.Length; offset += ChunkLength)
        {
            var length = Math.Min(ChunkLength, message.Length - offset);
            var flags = (offset == 0 ? FlagFirst : 0) | (offset + length == message.Length ? FlagLast : 0);
            output.Bytes(RdpProtocol.SendDataIndication(channelId,
                new ByteWriter(length + 8).U32((uint)message.Length).U32(flags).Bytes(message.Slice(offset, length)).Span));
        }
    }
}

/// <summary>Reassembles the chunks of virtual channel messages sent by the client.</summary>
public sealed class VirtualChannelAssembler
{
    private const int MaxMessage = 64 * 1024;

    private readonly ByteWriter _message = new();

    /// <summary>Adds a chunk; returns the message once complete.</summary>
    public byte[]? Append(ReadOnlySpan<byte> chunk)
    {
        var r = new ByteReader(chunk);
        r.U32(); // total length
        var flags = r.U32();
        if ((flags & VirtualChannelWriter.FlagFirst) != 0)
        {
            _message.Clear();
        }

        if (_message.Length + r.Remaining > MaxMessage)
        {
            throw new RdpProtocolException("Virtual channel message too large");
        }

        _message.Bytes(r.Rest);
        return (flags & VirtualChannelWriter.FlagLast) != 0 ? _message.ToArray() : null;
    }
}
