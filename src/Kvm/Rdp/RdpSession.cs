using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Kvm.Infrastructure;
using Kvm;
using Kvm.Rdp.Nla;
using Kvm.Video;
using Microsoft.Extensions.Logging;

namespace Kvm.Rdp;

/// <summary>One RDP client connection (MS-RDPBCGR connection sequence, then input + bitmap updates).</summary>
public sealed class RdpSession(TcpClient client, KvmManager manager, RdpFrameHub frames, X509Certificate2 certificate, string? user, string? password)
{
    private static readonly ILogger Log = KvmLog.For("rdp");

    private static readonly TimeSpan NegotiationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(1.5);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<List<RdpInputEvent>> _inputQueue =
        Channel.CreateUnbounded<List<RdpInputEvent>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private readonly string _peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
    private Stream _stream = client.GetStream();
    private RdpProtocols _requestedProtocols;
    private ConnectInitial? _connectInitial;
    private bool _infoReceived;
    private volatile bool _active;
    private volatile bool _suppressed;
    private volatile bool _refreshRequested = true;
    private volatile ClientCapabilities? _capabilities;
    private int _width;
    private int _height;
    private RdpInputHandler? _input;
    private Task? _inputTask;
    private RdpSound? _sound;
    private int _soundChannel = -1;

    private bool AuthRequired => user is not null && password is not null;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IDisposable? subscription = null;
        Task? sender = null;
        try
        {
            client.NoDelay = true;
            using (var negotiationCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                negotiationCts.CancelAfter(NegotiationTimeout);
                if (!await NegotiateAsync(negotiationCts.Token))
                {
                    return;
                }
            }

            subscription = frames.Subscribe(() =>
            {
                _firstFrame.TrySetResult();
                Signal();
            });
            sender = Task.Run(() => RunGuardedAsync(() => SendLoopAsync(cts.Token), cts), CancellationToken.None);
            await ReceiveLoopAsync(cts.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or AuthenticationException or ObjectDisposedException)
        {
            Log.LogDebug("RDP connection from {Peer} ended: {Message}", _peer, ex.Message);
        }
        catch (RdpProtocolException ex)
        {
            Log.LogWarning("RDP protocol error from {Peer}: {Message}", _peer, ex.Message);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "RDP session error ({Peer})", _peer);
        }
        finally
        {
            _active = false;
            cts.Cancel();
            subscription?.Dispose();
            _inputQueue.Writer.TryComplete();
            if (sender is not null)
            {
                await sender;
            }

            if (_inputTask is not null)
            {
                await _inputTask;
            }

            _input?.ReleaseAll();
            client.Dispose();
            Log.LogInformation("RDP client {Peer} disconnected", _peer);
        }
    }

    /// <summary>Runs a background part of the session; if it fails, the whole session ends.</summary>
    private async Task RunGuardedAsync(Func<Task> action, CancellationTokenSource cts)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            Log.LogDebug("RDP output to {Peer} ended: {Message}", _peer, ex.Message);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "RDP output error ({Peer})", _peer);
        }

        cts.Cancel();
    }

    // --- Connection initiation, TLS and NLA ---

    private async Task<bool> NegotiateAsync(CancellationToken token)
    {
        var (fastPath, request) = await ReadPduAsync(_stream, token);
        if (fastPath)
        {
            throw new RdpProtocolException("Expected X.224 Connection Request");
        }

        _requestedProtocols = RdpProtocol.ParseConnectionRequest(request);
        RdpProtocols selected;
        if (AuthRequired)
        {
            if (!_requestedProtocols.HasFlag(RdpProtocols.Hybrid))
            {
                Log.LogWarning("RDP client {Peer} does not support NLA, which is required when KVM_USER/KVM_PASSWORD are set", _peer);
                await WriteAsync(RdpProtocol.NegotiationFailure(RdpProtocol.NegFailureHybridRequired), token);
                return false;
            }

            selected = RdpProtocols.Hybrid;
        }
        else if (_requestedProtocols.HasFlag(RdpProtocols.Ssl))
        {
            selected = RdpProtocols.Ssl;
        }
        else
        {
            Log.LogWarning("RDP client {Peer} does not support TLS (standard RDP security is not implemented)", _peer);
            await WriteAsync(RdpProtocol.NegotiationFailure(RdpProtocol.NegFailureSslRequired), token);
            return false;
        }

        await WriteAsync(RdpProtocol.ConnectionConfirm(selected), token);

        var ssl = new SslStream(_stream, leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            ClientCertificateRequired = false,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        }, token);
        _stream = ssl;

        if (selected == RdpProtocols.Hybrid)
        {
            var authenticated = await CredSsp.AuthenticateAsync(ssl, certificate.GetPublicKey(), user!, password!, token);
            if (authenticated is null)
            {
                Log.LogWarning("RDP authentication failed from {Peer}", _peer);
                await Task.Delay(TimeSpan.FromSeconds(1), token); // slows down password guessing
                return false;
            }

            Log.LogInformation("RDP client {Peer} authenticated as {User}", _peer, authenticated);
        }

        return true;
    }

    // --- Receive side ---

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var (fastPath, pdu) = await ReadPduAsync(_stream, token);
            if (fastPath)
            {
                if (_active)
                {
                    _inputQueue.Writer.TryWrite(RdpInputParser.ParseFastPath(pdu));
                }

                continue;
            }

            var mcs = RdpProtocol.X224Payload(pdu);
            if (_connectInitial is null)
            {
                _connectInitial = RdpProtocol.ParseConnectInitial(mcs);
                for (var i = 0; i < _connectInitial.Channels.Count; i++)
                {
                    if (_connectInitial.Channels[i].Equals("rdpsnd", StringComparison.OrdinalIgnoreCase))
                    {
                        _soundChannel = RdpProtocol.FirstVirtualChannelId + i;
                    }
                }

                Log.LogInformation("RDP client {Peer} connecting: {Client}, channels: {Channels}", _peer,
                    RdpCapabilities.DescribeClient(_connectInitial.Core), string.Join(", ", _connectInitial.Channels));
                await WriteAsync(RdpProtocol.ConnectResponse(_requestedProtocols, _connectInitial.Channels.Count), token);
                continue;
            }

            switch (RdpProtocol.McsPduType(mcs))
            {
                case RdpProtocol.McsErectDomainRequest:
                    break;
                case RdpProtocol.McsAttachUserRequest:
                    await WriteAsync(RdpProtocol.AttachUserConfirm(), token);
                    break;
                case RdpProtocol.McsChannelJoinRequest:
                {
                    var joinChannel = RdpProtocol.ParseChannelJoinRequest(mcs);
                    await WriteAsync(RdpProtocol.ChannelJoinConfirm(joinChannel), token);
                    break;
                }
                case RdpProtocol.McsDisconnectProviderUltimatum:
                    return;
                case RdpProtocol.McsSendDataRequest:
                {
                    var (channel, data) = RdpProtocol.ParseSendDataRequest(mcs);
                    if (channel == RdpProtocol.IoChannelId)
                    {
                        if (!await HandleIoDataAsync(data, token))
                        {
                            return;
                        }
                    }
                    else if (channel == _soundChannel)
                    {
                        _sound?.Receive(data, token);
                    }

                    break;
                }
            }
        }
    }

    /// <summary>Handles a PDU on the I/O channel; returns false when the client asks to end the session.</summary>
    private async Task<bool> HandleIoDataAsync(byte[] data, CancellationToken token)
    {
        if (!_infoReceived)
        {
            var reader = new ByteReader(data);
            var flags = reader.U16();
            reader.U16();
            if ((flags & 0x0040) == 0)
            {
                throw new RdpProtocolException("Expected the Client Info PDU");
            }

            _infoReceived = true;
            Log.LogInformation("RDP client {Peer} logon info received (user: {User})", _peer, ParseInfoUser(reader.Rest));
            await WriteAsync(RdpProtocol.LicenseValidClient(), token);
            await DetermineDesktopSizeAsync(token);
            await WriteAsync(RdpCapabilities.DemandActive(_width, _height), token);
            return true;
        }

        var r = new ByteReader(data);
        var totalLength = r.U16();
        if (totalLength == 0x8000)
        {
            return true; // flow control PDU
        }

        var pduType = r.U16() & 0x0F;
        r.U16(); // pduSource
        switch (pduType)
        {
            case RdpProtocol.PduTypeConfirmActive:
            {
                var caps = RdpCapabilities.ParseConfirmActive(r.Rest);
                _capabilities = caps;
                Log.LogDebug("RDP client {Peer} confirmed capabilities: {Capabilities}", _peer, caps);
                break;
            }

            case RdpProtocol.PduTypeData:
            {
                r.U32(); // shareId
                r.U8();
                r.U8();
                r.U16(); // uncompressedLength
                var pduType2 = r.U8();
                r.U8();
                r.U16();
                var payload = r.Rest.ToArray();
                return await HandleDataPduAsync(pduType2, payload, token);
            }
        }

        return true;
    }

    private async Task<bool> HandleDataPduAsync(byte pduType2, byte[] payload, CancellationToken token)
    {
        switch (pduType2)
        {
            case RdpProtocol.PduType2Synchronize:
                await WriteAsync(RdpCapabilities.Synchronize(), token);
                break;
            case RdpProtocol.PduType2Control:
            {
                var action = new ByteReader(payload).U16();
                if (action == 4)
                {
                    await WriteAsync(RdpCapabilities.ControlCooperate(), token);
                }
                else if (action == 1)
                {
                    await WriteAsync(RdpCapabilities.ControlGranted(), token);
                }

                break;
            }

            case RdpProtocol.PduType2FontList:
                await WriteAsync(RdpCapabilities.FontMap(), token);
                if (!_active)
                {
                    Log.LogInformation("RDP session active for {Peer} ({Width}x{Height})", _peer, _width, _height);
                }

                _active = true;
                RequestRefresh();
                if (_sound is null && _soundChannel >= 0)
                {
                    _sound = new RdpSound(manager, (ushort)_soundChannel, (data, soundToken) => WriteAsync(data, soundToken), _peer);
                    await _sound.StartAsync(token);
                }

                break;
            case RdpProtocol.PduType2Input:
                if (_active)
                {
                    _inputQueue.Writer.TryWrite(RdpInputParser.ParseSlowPath(payload));
                }

                break;
            case RdpProtocol.PduType2RefreshRect:
                RequestRefresh();
                break;
            case RdpProtocol.PduType2SuppressOutput:
                _suppressed = payload.Length > 0 && payload[0] == 0;
                if (!_suppressed)
                {
                    RequestRefresh();
                }

                break;
            case RdpProtocol.PduType2ShutdownRequest:
                return false;
        }

        return true;
    }

    private static string ParseInfoUser(ReadOnlySpan<byte> info)
    {
        try
        {
            var r = new ByteReader(info);
            r.U32(); // codePage
            var flags = r.U32();
            var cbDomain = r.U16();
            var cbUser = r.U16();
            r.Skip(6);
            var unicode = (flags & 0x10) != 0;
            r.Skip(cbDomain + (unicode ? 2 : 1));
            var name = r.Bytes(cbUser);
            return unicode ? Encoding.Unicode.GetString(name) : Encoding.ASCII.GetString(name);
        }
        catch (RdpProtocolException)
        {
            return "?";
        }
    }

    // --- Send side ---

    private void RequestRefresh()
    {
        _refreshRequested = true;
        Signal();
    }

    /// <summary>Wakes up the send loop.</summary>
    private void Signal()
    {
        lock (_signal)
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>The desktop is announced with the size of the video, so wait briefly for a first frame.</summary>
    private async Task DetermineDesktopSizeAsync(CancellationToken token)
    {
        await Task.WhenAny(_firstFrame.Task, Task.Delay(FirstFrameTimeout, token));
        token.ThrowIfCancellationRequested();
        var frame = frames.TryAcquire(0);
        _width = frame?.Width ?? (int)Math.Max(64, manager.Width);
        _height = frame?.Height ?? (int)Math.Max(64, manager.Height);
        frame?.Release();
        var input = new RdpInputHandler(manager, _width, _height);
        _input = input;
        _inputTask = Task.Run(() => InputLoopAsync(input), CancellationToken.None);
    }

    /// <summary>
    /// Forwards the input on its own, so that slow HID writes never hold up the reception of other PDUs.
    /// Pointer positions that piled up meanwhile are merged into the latest one.
    /// </summary>
    private async Task InputLoopAsync(RdpInputHandler input)
    {
        var events = new List<RdpInputEvent>();
        while (await _inputQueue.Reader.WaitToReadAsync())
        {
            events.Clear();
            while (_inputQueue.Reader.TryRead(out var batch))
            {
                events.AddRange(batch);
            }

            try
            {
                input.Handle(RdpInputHandler.MergeMoves(events));
            }
            catch (Exception ex)
            {
                Log.LogError(ex, "RDP input error ({Peer})", _peer);
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken token)
    {
        IRdpVideoEncoder? encoder = null;
        TileTracker? tracker = null;
        YuvFrame? frame = null;
        var output = new ByteWriter(256 * 1024);
        var boundaries = new List<int>();
        var pacer = new SendPacer(client.Client);
        long lastSequence = 0;
        var timeout = Timeout.InfiniteTimeSpan;
        var statistics = new SendStatistics();
        try
        {
            while (true)
            {
                await _signal.WaitAsync(timeout, token);
                timeout = Timeout.InfiniteTimeSpan;
                if (!_active || _suppressed || _capabilities is not { } capabilities)
                {
                    continue;
                }

                var newer = frames.TryAcquire(lastSequence);
                if (newer is not null)
                {
                    frame?.Release();
                    frame = newer;
                    lastSequence = newer.Sequence;
                }

                if (frame is null)
                {
                    continue;
                }

                if (frame.Width != _width || frame.Height != _height)
                {
                    await ReactivateAsync(frame.Width, frame.Height, token);
                    encoder = null;
                    tracker = null;
                    continue;
                }

                if (encoder is null)
                {
                    encoder = CreateEncoder(capabilities);
                    Log.LogInformation("RDP video for {Peer}: {Width}x{Height}, {Encoder}", _peer, _width, _height, encoder.Name);
                }

                if (tracker is null || !tracker.Matches(frame))
                {
                    tracker = new TileTracker(frame);
                }

                if (_refreshRequested)
                {
                    _refreshRequested = false;
                    tracker.Invalidate();
                }

                if (newer is not null && !pacer.Slow)
                {
                    frames.RequestNext(); // decoded while this one is being encoded
                }

                var tiles = tracker.Select(frame, newer is not null, pacer.MotionQuality, Environment.TickCount64);
                if (tiles.Count > 0)
                {
                    output.Clear();
                    boundaries.Clear();
                    var started = Stopwatch.GetTimestamp();
                    encoder.Encode(frame, tiles, output, boundaries);
                    statistics.Add(tiles.Count, output.Length, Stopwatch.GetElapsedTime(started));
                    started = Stopwatch.GetTimestamp();
                    var start = 0;
                    foreach (var end in boundaries)
                    {
                        await WriteAsync(output.Memory[start..end], token);
                        start = end;
                    }

                    await pacer.WaitUntilSentAsync(started, token);
                    if (Log.IsEnabled(LogLevel.Debug) && statistics.TakeSummary() is { } summary)
                    {
                        Log.LogDebug("RDP video for {Peer}: {Summary}, sent in {Latency:0.0} ms", _peer, summary, pacer.AverageMs);
                    }
                }

                if (newer is not null)
                {
                    Signal(); // look for the next frame right away (asks for it if there is none yet)
                }
                else if (tracker.RefinementPending)
                {
                    timeout = TimeSpan.FromMilliseconds(50);
                }
            }
        }
        finally
        {
            frame?.Release();
        }
    }

    /// <summary>Accumulates figures for the debug log.</summary>
    private struct SendStatistics()
    {
        private long _since = Stopwatch.GetTimestamp();
        private int _frames;
        private int _tiles;
        private long _bytes;
        private TimeSpan _encoding;

        public void Add(int tiles, int bytes, TimeSpan encoding)
        {
            _frames++;
            _tiles += tiles;
            _bytes += bytes;
            _encoding += encoding;
        }

        /// <summary>A summary every 5 seconds, null otherwise.</summary>
        public string? TakeSummary()
        {
            var elapsed = Stopwatch.GetElapsedTime(_since);
            if (elapsed < TimeSpan.FromSeconds(5))
            {
                return null;
            }

            var summary = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{_frames / elapsed.TotalSeconds:0.0} updates/s, {_tiles / _frames} tiles each, {_bytes * 8 / elapsed.TotalSeconds / 1e6:0.0} Mbit/s, encoded in {_encoding.TotalMilliseconds / _frames:0.0} ms");
            this = new SendStatistics();
            return summary;
        }
    }

    private IRdpVideoEncoder CreateEncoder(ClientCapabilities capabilities)
    {
        const int minimumUpdateSize = 96 * 1024; // one worst-case tile
        if (capabilities is { FastPathOutput: true, SurfaceBitsCommand: { } command, Rfx: { } rfx } && capabilities.MultifragmentMaxRequestSize >= minimumUpdateSize)
        {
            return new RfxVideoEncoder(_width, _height, rfx, command, (int)Math.Min(capabilities.MultifragmentMaxRequestSize, int.MaxValue));
        }

        return new PlanarVideoEncoder(_width, _height, capabilities.FastPathOutput);
    }

    /// <summary>Deactivation-reactivation sequence: tells the client the desktop size changed.</summary>
    private async Task ReactivateAsync(int width, int height, CancellationToken token)
    {
        Log.LogInformation("RDP desktop resized for {Peer}: {Width}x{Height}", _peer, width, height);
        _active = false;
        _width = width;
        _height = height;
        _input?.Resize(width, height);
        await WriteAsync(RdpProtocol.DeactivateAll(), token);
        await WriteAsync(RdpCapabilities.DemandActive(width, height), token);
    }

    // --- Framing ---

    private async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        await _writeLock.WaitAsync(token);
        try
        {
            await _stream.WriteAsync(data, token);
            await _stream.FlushAsync(token);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Reads one TPKT (returns its payload) or fast-path PDU (returns the whole PDU).</summary>
    public static async Task<(bool FastPath, byte[] Pdu)> ReadPduAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, token);

        if (header[0] == 0x03)
        {
            var rest = new byte[2];
            await stream.ReadExactlyAsync(rest, token);
            var length = (rest[0] << 8) | rest[1];
            if (length < 4)
            {
                throw new RdpProtocolException("Invalid TPKT length");
            }

            var payload = new byte[length - 4];
            await stream.ReadExactlyAsync(payload, token);
            return (false, payload);
        }

        if ((header[0] & 0x03) != 0)
        {
            throw new RdpProtocolException($"Unexpected PDU header 0x{header[0]:x2}");
        }

        int total;
        int headerLength;
        if ((header[1] & 0x80) != 0)
        {
            var low = new byte[1];
            await stream.ReadExactlyAsync(low, token);
            total = ((header[1] & 0x7F) << 8) | low[0];
            headerLength = 3;
        }
        else
        {
            total = header[1];
            headerLength = 2;
        }

        if (total < headerLength)
        {
            throw new RdpProtocolException("Invalid fast-path length");
        }

        var pdu = new byte[total];
        pdu[0] = header[0];
        pdu[1] = header[1];
        if (headerLength == 3)
        {
            pdu[2] = (byte)(total & 0xFF);
        }

        await stream.ReadExactlyAsync(pdu.AsMemory(headerLength), token);
        return (true, pdu);
    }
}
