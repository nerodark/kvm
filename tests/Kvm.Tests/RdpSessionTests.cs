using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Kvm;
using Kvm.Rdp;
using Kvm.Rdp.Nla;

namespace Kvm.Tests;

public class RdpSessionTests
{
    /// <summary>Just enough of an RDP client to reach the active state, as mstsc does.</summary>
    private sealed class MiniClient : IDisposable
    {
        private const int UserId = 1006;
        private readonly TcpClient _tcp = new();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
        private Stream _stream = Stream.Null;

        public CancellationToken Token => _timeout.Token;

        public async Task<byte[]> ConnectAsync(int port, RdpProtocols protocols)
        {
            await _tcp.ConnectAsync("127.0.0.1", port, Token);
            _stream = _tcp.GetStream();
            var request = new ByteWriter();
            request.U8(14).U8(0xE0).Zeros(5).U8(1).U8(0).U16(8).U32((uint)protocols);
            await _stream.WriteAsync(RdpProtocol.Tpkt(request.Span), Token);
            return (await RdpSession.ReadPduAsync(_stream, Token)).Pdu;
        }

        public async Task StartTlsAsync()
        {
            var tls = new SslStream(_stream, false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync("kvm");
            _stream = tls;
        }

        public Task WriteAsync(byte[] data) => _stream.WriteAsync(data, Token).AsTask();

        public Task<(bool FastPath, byte[] Pdu)> ReadAsync() => RdpSession.ReadPduAsync(_stream, Token);

        public async Task SendConnectInitialAsync(params string[] channels)
        {
            var blocks = new ByteWriter();
            blocks.U16(0xC001).U16(136).U32(0x00080004).U16(1280).U16(720).U16(0).U16(0).U32(0x40C).U32(0).Zeros(32).Zeros(136 - 4 - 52);
            blocks.U16(0xC003).U16(8 + 12 * channels.Length).U32((uint)channels.Length);
            foreach (var channel in channels)
            {
                blocks.Bytes(Encoding.ASCII.GetBytes(channel.PadRight(8, '\0'))).U32(0);
            }

            var gcc = new ByteWriter();
            gcc.Bytes("Duca"u8);
            RdpProtocol.WritePerLength(gcc, blocks.Length);
            gcc.Bytes(blocks.Span);
            var mcs = new ByteWriter();
            mcs.Bytes([0x7F, 0x65, 0x82]).U16BE(gcc.Length + 17);
            mcs.Bytes([4, 0, 4, 0, 1, 1, 0xFF, 0x30, 0, 0x30, 0, 0x30, 0, 4, 0x82]).U16BE(gcc.Length).Bytes(gcc.Span);
            await WriteAsync(RdpProtocol.X224Data(mcs.Span));
        }

        public Task SendDataAsync(int channel, ReadOnlySpan<byte> data)
        {
            var w = new ByteWriter();
            w.U8(25 << 2).U16BE(UserId).U16BE(channel).U8(0x70); // sendDataRequest is choice 25 of DomainMCSPDU
            RdpProtocol.WritePerLength(w, data.Length);
            return WriteAsync(RdpProtocol.X224Data(w.Bytes(data).Span));
        }

        public Task SendShareDataAsync(byte type, ReadOnlySpan<byte> payload)
        {
            var body = new ByteWriter();
            body.U32(RdpProtocol.ShareId).U8(0).U8(1).U16(payload.Length + 4).U8(type).U8(0).U16(0).Bytes(payload);
            return SendShareControlAsync(RdpProtocol.PduTypeData, body.Span);
        }

        public Task SendShareControlAsync(int type, ReadOnlySpan<byte> body) =>
            SendDataAsync(RdpProtocol.IoChannelId, new ByteWriter().U16(body.Length + 6).U16(type | 0x10).U16(UserId).Bytes(body).Span);

        /// <summary>Reads until a slow-path PDU arrives on the channel and returns its data.</summary>
        public async Task<byte[]> ReadChannelAsync(int channel)
        {
            while (true)
            {
                var (fastPath, pdu) = await ReadAsync();
                if (!fastPath && ChannelData(pdu) is var (received, data) && received == channel)
                {
                    return data;
                }
            }
        }

        private static (int Channel, byte[] Data) ChannelData(byte[] pdu)
        {
            var r = new ByteReader(RdpProtocol.X224Payload(pdu));
            Assert.Equal(0x68, r.U8());
            r.U16BE();
            int channel = r.U16BE();
            r.U8();
            return (channel, r.Bytes(RdpProtocol.ReadPerLength(ref r)).ToArray());
        }

        public async Task ActivateAsync(params string[] channels)
        {
            await SendConnectInitialAsync(channels);
            await ReadAsync();
            await WriteAsync(RdpProtocol.X224Data([0x04, 1, 0, 1, 0]));
            await WriteAsync(RdpProtocol.X224Data([0x28]));
            await ReadAsync();
            await WriteAsync(RdpProtocol.X224Data([0x38, 0x03, 0xEE, 0x03, 0xEB]));
            await ReadAsync();
            await SendDataAsync(RdpProtocol.IoChannelId, new ByteWriter().U16(0x40).U16(0).U32(0).U32(0x10).Zeros(10).Zeros(10).Span);
            await ReadChannelAsync(RdpProtocol.IoChannelId); // licence
            await ReadChannelAsync(RdpProtocol.IoChannelId); // demand active
            await SendShareControlAsync(RdpProtocol.PduTypeConfirmActive, ConfirmActive());
            await SendShareDataAsync(RdpProtocol.PduType2Synchronize, [1, 0, 0xEA, 3]);
            await SendShareDataAsync(RdpProtocol.PduType2Control, [4, 0, 0, 0, 0, 0, 0, 0]);
            await SendShareDataAsync(RdpProtocol.PduType2Control, [1, 0, 0, 0, 0, 0, 0, 0]);
            await SendShareDataAsync(RdpProtocol.PduType2FontList, [0, 0, 0, 0, 3, 0, 50, 0]);
        }

        public void Dispose()
        {
            _stream.Dispose();
            _tcp.Dispose();
            _timeout.Dispose();
        }
    }

    /// <summary>The relevant capability sets, as sent by mstsc on Windows 11 (RemoteFX Image, no video RemoteFX).</summary>
    internal static byte[] ConfirmActive()
    {
        var caps = Convert.FromHexString(
            "01001800010003000002000000000D040000000000000000" + "02001C0020000100010001000005D002000001000100001A01000000" +
            "1A000800FFFF3F00" + "1C000C001200000000000000" + "1E00080002000000" +
            "1D005F0002B91B8DCA0F004F15589FAE2D1A87E2D6010300010103D4CC44278A9D744E803C0ECBEEA19C54053100310000000100000025000000C0CB080000000100C1CB1D00000001C0CF0200080000014000020101010001400002010104");
        return new ByteWriter().U32(RdpProtocol.ShareId).U16(1002).U16(6).U16(caps.Length + 4).Bytes("MSTSC\0"u8).U16(6).U16(0).Bytes(caps).ToArray();
    }

    private static RdpServer StartServer(ManagerFixture fixture, RdpFrameHub hub, string? user = null, string? password = null)
    {
        var server = new RdpServer(fixture.Manager, new RdpServerOptions
        {
            Bind = "127.0.0.1",
            Port = 0,
            User = user,
            Password = password,
            CertificatePath = Path.Combine(fixture.Root, "rdp.pfx"),
        }, hub);
        Assert.True(server.Start());
        return server;
    }

    [Fact]
    public void ParsesTheCapabilitiesOfMstsc()
    {
        var capabilities = RdpCapabilities.ParseConfirmActive(ConfirmActive());

        Assert.True(capabilities.FastPathOutput);
        Assert.Equal(0x3FFFFFu, capabilities.MultifragmentMaxRequestSize);
        Assert.Equal(1, capabilities.SurfaceBitsCommand);
        Assert.Equal(new ClientRfx(5, Rlgr1: false, ImageMode: true), capabilities.Rfx);
    }

    [Fact]
    public async Task ClientReceivesVideoAndAudioAndControlsTheKeyboard()
    {
        using var fixture = new ManagerFixture(settings: new KvmSettings { Width = 640, Height = 480 });
        fixture.Audio.PcmBlocks.AddRange(Enumerable.Range(1, 3).Select(value => Enumerable.Repeat((byte)value, 3840).ToArray()));
        using var hub = new RdpFrameHub(fixture.Manager, _ => null);
        using var server = StartServer(fixture, hub);
        using var client = new MiniClient();

        var confirm = await client.ConnectAsync(server.Port, RdpProtocols.Ssl | RdpProtocols.Hybrid);
        Assert.Equal((uint)RdpProtocols.Ssl, BitConverter.ToUInt32(confirm, 11));
        await client.StartTlsAsync();
        await client.ActivateAsync("rdpsnd");

        // Video: the placeholder covers the whole desktop.
        var pdus = new ByteWriter();
        while (pdus.Length == 0 || !IsLastFragment(pdus))
        {
            var (fastPath, pdu) = await client.ReadAsync();
            if (fastPath)
            {
                _lastFragment = pdus.Length;
                pdus.Bytes(pdu);
            }
        }

        Assert.Equal((0, 0, 640, 480), Assert.Single(RdpVideoTests.SurfaceCommands(pdus.Span)).Rectangle);

        // Audio: accept the offered format and receive the first block. The formats may already have gone by while
        // waiting for the video, which does not matter: there is only one.
        var formats = new ByteWriter();
        formats.U8(7).U8(0).U16(38).Zeros(14).U16(1).U8(0).U16(8).U8(0)
            .U16(1).U16(2).U32(48000).U32(192000).U16(4).U16(16).U16(0);
        await client.SendDataAsync(1004, new ByteWriter().U32((uint)formats.Length).U32(3).Bytes(formats.Span).Span);
        var assembler = new VirtualChannelAssembler();
        byte[]? wave = null;
        while (wave is null || wave[0] != 0x0D)
        {
            wave = assembler.Append(await client.ReadChannelAsync(1004));
        }

        Assert.Equal(3840 + 16, wave.Length);
        Assert.All(wave[16..], value => Assert.Equal(1, value));

        // Keyboard: press and release A.
        await client.WriteAsync([0x08, 0x06, 0x00, 0x1E, 0x01, 0x1E]);
        while (fixture.Hid.Writes.Count < 2)
        {
            await Task.Delay(10, client.Token);
        }

        Assert.Equal([0, 0, 4, 0, 0, 0, 0, 0], fixture.Hid.Writes[0].Data);
        Assert.Equal(new byte[8], fixture.Hid.Writes[1].Data);
    }

    private int _lastFragment;

    private bool IsLastFragment(ByteWriter pdus) => (pdus.Span[_lastFragment + 3] >> 4) is 0 or 1;

    [Fact]
    public async Task ClientWithoutNlaIsRefusedWhenCredentialsAreConfigured()
    {
        using var fixture = new ManagerFixture();
        using var hub = new RdpFrameHub(fixture.Manager, _ => null);
        using var server = StartServer(fixture, hub, "admin", "secret");
        using var client = new MiniClient();

        var answer = await client.ConnectAsync(server.Port, RdpProtocols.Ssl);

        Assert.Equal(3, answer[7]); // RDP_NEG_FAILURE
        Assert.Equal(RdpProtocol.NegFailureHybridRequired, BitConverter.ToUInt32(answer, 11));
    }

    [Fact]
    public void NtlmHashesMatchTheSpecification()
    {
        // MS-NLMP 4.2.4.1.1 and RFC 1320.
        Assert.Equal("0C868A403BFD7A93A3001EF22EF02E3F", Convert.ToHexString(NtlmServer.NtOwfV2("Password", "User", "Domain")));
        Assert.Equal("A448017AAF21D8525FC10AE87AA6729D", Convert.ToHexString(Md4.Hash("abc"u8)));
    }

    [Fact]
    public void PointerMovesAreMergedButClicksKeepTheirPosition()
    {
        RdpInputEvent[] events =
        [
            new RdpMouseEvent(0x0800, 1, 1), new RdpMouseEvent(0x0800, 2, 2), new RdpMouseEvent(0x9000, 2, 2),
            new RdpMouseEvent(0x0800, 3, 3), new RdpMouseEvent(0x0800, 4, 4), new RdpMouseEvent(0x1000, 4, 4),
        ];

        Assert.Equal([events[1], events[2], events[4], events[5]], RdpInputHandler.MergeMoves(events));
    }

    [Fact]
    public void RegainingTheFocusReleasesHeldKeysAndIgnoresTheNumLockToggle()
    {
        using var fixture = new ManagerFixture();
        var input = new RdpInputHandler(fixture.Manager, 1920, 1080);

        input.Handle([new RdpKeyEvent(0x38, false, false, false)]); // Alt goes down, then the window loses the focus
        Assert.NotEqual(0, input.Modifiers);
        input.Handle([new RdpSynchronizeEvent(), new RdpKeyEvent(0x45, false, false, false), new RdpKeyEvent(0x45, false, false, true)]);

        Assert.Equal(0, input.Modifiers);
        Assert.DoesNotContain(fixture.Hid.Writes, write => write.Data.Length == 8 && write.Data[2] == 0x53);
    }
}
