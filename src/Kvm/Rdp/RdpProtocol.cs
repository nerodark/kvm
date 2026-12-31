using System.Text;

namespace Kvm.Rdp;

[Flags]
public enum RdpProtocols : uint
{
    Rdp = 0,
    Ssl = 1,
    Hybrid = 2,
    RdsTls = 4,
    HybridEx = 8,
}

public sealed record ClientCoreData(ushort DesktopWidth, ushort DesktopHeight, ushort SupportedColorDepths, ushort EarlyCapabilityFlags, string ClientName, uint KeyboardLayout);

public sealed record ConnectInitial(ClientCoreData? Core, IReadOnlyList<string> Channels, bool HasMessageChannel);

/// <summary>
/// Encoders/decoders for the RDP connection layers: TPKT (RFC 1006), X.224 (ISO 8073), T.125 MCS (BER/PER)
/// and T.124 GCC conference create PDUs carrying RDP client/server data blocks (MS-RDPBCGR 2.2.1).
/// </summary>
public static class RdpProtocol
{
    public const ushort ServerChannelId = 1002;
    public const ushort IoChannelId = 1003;
    public const ushort FirstVirtualChannelId = 1004;
    public const uint ShareId = 0x000103EA;

    public const uint NegFailureSslRequired = 1;
    public const uint NegFailureHybridRequired = 5;

    // --- TPKT / X.224 ---

    public static byte[] Tpkt(ReadOnlySpan<byte> payload)
    {
        var w = new ByteWriter(payload.Length + 4);
        w.U8(3).U8(0).U16BE(payload.Length + 4).Bytes(payload);
        return w.ToArray();
    }

    /// <summary>Wraps an MCS PDU in TPKT + X.224 Data TPDU (02 F0 80).</summary>
    public static byte[] X224Data(ReadOnlySpan<byte> mcs)
    {
        var w = new ByteWriter(mcs.Length + 7);
        w.U8(3).U8(0).U16BE(mcs.Length + 7).U8(2).U8(0xF0).U8(0x80).Bytes(mcs);
        return w.ToArray();
    }

    /// <summary>Strips the X.224 Data TPDU header from a TPKT payload.</summary>
    public static ReadOnlySpan<byte> X224Payload(ReadOnlySpan<byte> tpktPayload)
    {
        if (tpktPayload.Length < 3 || tpktPayload[1] != 0xF0)
        {
            throw new RdpProtocolException("Expected an X.224 Data TPDU");
        }

        return tpktPayload[(tpktPayload[0] + 1)..];
    }

    /// <summary>Parses an X.224 Connection Request; returns the requested protocols (RDP if no RDP_NEG_REQ).</summary>
    public static RdpProtocols ParseConnectionRequest(ReadOnlySpan<byte> tpktPayload)
    {
        if (tpktPayload.Length < 7 || (tpktPayload[1] & 0xF0) != 0xE0)
        {
            throw new RdpProtocolException("Expected an X.224 Connection Request");
        }

        var variable = tpktPayload[7..(tpktPayload[0] + 1)];
        // Optional routing token / cookie terminated by CRLF.
        var crlf = variable.IndexOf("\r\n"u8);
        if (crlf >= 0)
        {
            variable = variable[(crlf + 2)..];
        }

        if (variable.Length >= 8 && variable[0] == 0x01)
        {
            var reader = new ByteReader(variable[4..]);
            return (RdpProtocols)reader.U32();
        }

        return RdpProtocols.Rdp;
    }

    public static byte[] ConnectionConfirm(RdpProtocols selected)
    {
        var w = new ByteWriter(19);
        w.U8(0x0E).U8(0xD0).U16BE(0).U16BE(0x1234).U8(0);
        w.U8(0x02).U8(0x01).U16(8).U32((uint)selected); // RDP_NEG_RSP, EXTENDED_CLIENT_DATA_SUPPORTED
        return Tpkt(w.Span);
    }

    public static byte[] NegotiationFailure(uint failureCode)
    {
        var w = new ByteWriter(19);
        w.U8(0x0E).U8(0xD0).U16BE(0).U16BE(0x1234).U8(0);
        w.U8(0x03).U8(0).U16(8).U32(failureCode); // RDP_NEG_FAILURE
        return Tpkt(w.Span);
    }

    // --- BER (MCS Connect Initial / Response) ---

    private static int BerLength(ref ByteReader reader)
    {
        var first = reader.U8();
        if (first < 0x80)
        {
            return first;
        }

        var count = first & 0x7F;
        var length = 0;
        for (var i = 0; i < count; i++)
        {
            length = (length << 8) | reader.U8();
        }

        return length;
    }

    private static void BerExpect(ref ByteReader reader, byte tag)
    {
        var actual = reader.U8();
        if (actual != tag)
        {
            throw new RdpProtocolException($"Unexpected BER tag 0x{actual:x2}, expected 0x{tag:x2}");
        }
    }

    private static void BerSkip(ref ByteReader reader, byte tag)
    {
        BerExpect(ref reader, tag);
        reader.Skip(BerLength(ref reader));
    }

    private static void WriteBerLength(ByteWriter w, int length)
    {
        if (length < 0x80)
        {
            w.U8(length);
        }
        else if (length < 0x100)
        {
            w.U8(0x81).U8(length);
        }
        else
        {
            w.U8(0x82).U16BE(length);
        }
    }

    // --- PER ---

    public static void WritePerLength(ByteWriter w, int length)
    {
        if (length < 0x80)
        {
            w.U8(length);
        }
        else
        {
            w.U16BE(0x8000 | length);
        }
    }

    public static int ReadPerLength(ref ByteReader reader)
    {
        int first = reader.U8();
        return (first & 0x80) != 0 ? ((first & 0x7F) << 8) | reader.U8() : first;
    }

    /// <summary>Parses MCS Connect Initial (BER) and the GCC Conference Create Request client data blocks.</summary>
    public static ConnectInitial ParseConnectInitial(ReadOnlySpan<byte> mcs)
    {
        var r = new ByteReader(mcs);
        if (r.U8() != 0x7F || r.U8() != 0x65)
        {
            throw new RdpProtocolException("Expected MCS Connect Initial");
        }

        BerLength(ref r);
        BerSkip(ref r, 0x04); // callingDomainSelector
        BerSkip(ref r, 0x04); // calledDomainSelector
        BerSkip(ref r, 0x01); // upwardFlag
        BerSkip(ref r, 0x30); // targetParameters
        BerSkip(ref r, 0x30); // minimumParameters
        BerSkip(ref r, 0x30); // maximumParameters
        BerExpect(ref r, 0x04);
        var userDataLength = BerLength(ref r);
        var gcc = r.Bytes(userDataLength);

        // GCC Conference Create Request: locate the H.221 key "Duca", followed by the PER length of the blocks.
        var duca = gcc.IndexOf("Duca"u8);
        if (duca < 0)
        {
            throw new RdpProtocolException("GCC Conference Create Request without client data");
        }

        var gr = new ByteReader(gcc[(duca + 4)..]);
        var blocksLength = ReadPerLength(ref gr);
        var blocks = new ByteReader(gr.Bytes(Math.Min(blocksLength, gr.Remaining)));

        ClientCoreData? core = null;
        var channels = new List<string>();
        var hasMessageChannel = false;
        while (blocks.Remaining >= 4)
        {
            var type = blocks.U16();
            var length = blocks.U16();
            if (length < 4)
            {
                throw new RdpProtocolException("Invalid client data block length");
            }

            var block = blocks.Bytes(Math.Min(length - 4, blocks.Remaining));
            switch (type)
            {
                case 0xC001:
                    core = ParseClientCore(block);
                    break;
                case 0xC003:
                {
                    var br = new ByteReader(block);
                    var count = br.U32();
                    for (var i = 0; i < count && br.Remaining >= 12; i++)
                    {
                        var name = Encoding.ASCII.GetString(br.Bytes(8)).TrimEnd('\0');
                        br.U32(); // options
                        channels.Add(name);
                    }

                    break;
                }

                case 0xC006:
                    hasMessageChannel = true;
                    break;
            }
        }

        return new ConnectInitial(core, channels, hasMessageChannel);
    }

    private static ClientCoreData ParseClientCore(ReadOnlySpan<byte> block)
    {
        var r = new ByteReader(block);
        r.U32(); // version
        var width = r.U16();
        var height = r.U16();
        r.U16(); // colorDepth
        r.U16(); // SASSequence
        var layout = r.U32();
        r.U32(); // clientBuild
        var name = Encoding.Unicode.GetString(r.Bytes(32)).TrimEnd('\0');
        ushort supportedColorDepths = 0;
        ushort earlyFlags = 0;
        // keyboardType, subType, functionKey, imeFileName(64), postBeta2ColorDepth, productId, serialNumber, highColorDepth
        const int optionalOffset = 12 + 64 + 2 + 2 + 4 + 2;
        if (r.Remaining >= optionalOffset + 4)
        {
            r.Skip(optionalOffset);
            supportedColorDepths = r.U16();
            earlyFlags = r.U16();
        }

        return new ClientCoreData(width, height, supportedColorDepths, earlyFlags, name, layout);
    }

    /// <summary>Builds the MCS Connect Response with SC_CORE, SC_NET and SC_SECURITY (no encryption: TLS/NLA).</summary>
    public static byte[] ConnectResponse(RdpProtocols requestedProtocols, int channelCount)
    {
        var data = new ByteWriter();
        data.U16(0x0C01).U16(16).U32(0x00080004).U32((uint)requestedProtocols).U32(0); // SC_CORE
        var netLength = 8 + 2 * channelCount + (channelCount % 2 == 1 ? 2 : 0);
        data.U16(0x0C03).U16(netLength).U16(IoChannelId).U16(channelCount); // SC_NET
        for (var i = 0; i < channelCount; i++)
        {
            data.U16(FirstVirtualChannelId + i);
        }

        if (channelCount % 2 == 1)
        {
            data.U16(0);
        }

        data.U16(0x0C02).U16(12).U32(0).U32(0); // SC_SECURITY: ENCRYPTION_METHOD_NONE, ENCRYPTION_LEVEL_NONE

        // GCC Conference Create Response (PER), as emitted by Windows servers (MS-RDPBCGR 4.1.4).
        var gcc = new ByteWriter();
        gcc.Bytes([0x00, 0x05, 0x00, 0x14, 0x7C, 0x00, 0x01, 0x2A, 0x14, 0x76, 0x0A, 0x01, 0x01, 0x00, 0x01, 0xC0, 0x00]);
        gcc.Bytes("McDn"u8);
        WritePerLength(gcc, data.Length);
        gcc.Bytes(data.Span);

        var body = new ByteWriter();
        body.Bytes([0x0A, 0x01, 0x00]); // result: rt-successful
        body.Bytes([0x02, 0x01, 0x00]); // calledConnectId
        body.Bytes([0x30, 0x1A, 0x02, 0x01, 0x22, 0x02, 0x01, 0x03, 0x02, 0x01, 0x00, 0x02, 0x01, 0x01, 0x02, 0x01, 0x00,
            0x02, 0x01, 0x01, 0x02, 0x03, 0x00, 0xFF, 0xF8, 0x02, 0x01, 0x02]); // domainParameters
        body.U8(0x04);
        WriteBerLength(body, gcc.Length);
        body.Bytes(gcc.Span);

        var mcs = new ByteWriter();
        mcs.U8(0x7F).U8(0x66);
        WriteBerLength(mcs, body.Length);
        mcs.Bytes(body.Span);
        return X224Data(mcs.Span);
    }

    // --- MCS domain PDUs (PER) ---

    public const int McsErectDomainRequest = 1;
    public const int McsDisconnectProviderUltimatum = 8;
    public const int McsAttachUserRequest = 10;
    public const int McsChannelJoinRequest = 14;
    public const int McsSendDataRequest = 25;

    public static int McsPduType(ReadOnlySpan<byte> mcs) => mcs.Length == 0 ? -1 : mcs[0] >> 2;

    public static byte[] AttachUserConfirm()
    {
        var w = new ByteWriter(4);
        w.U8(0x2E).U8(0x00); // choice + PER enum padding byte
        w.U16BE(1006);
        return X224Data(w.Span);
    }

    public static ushort ParseChannelJoinRequest(ReadOnlySpan<byte> mcs)
    {
        var r = new ByteReader(mcs[1..]);
        r.U16BE(); // initiator
        return r.U16BE();
    }

    public static byte[] ChannelJoinConfirm(ushort channelId)
    {
        var w = new ByteWriter(8);
        w.U8(0x3E).U8(0x00); // choice + PER enum padding byte
        w.U16BE(1006).U16BE(channelId).U16BE(channelId);
        return X224Data(w.Span);
    }

    /// <summary>Parses an MCS Send Data Request, returning the channel and the user data.</summary>
    public static (ushort ChannelId, byte[] Data) ParseSendDataRequest(ReadOnlySpan<byte> mcs)
    {
        var r = new ByteReader(mcs[1..]);
        r.U16BE(); // initiator
        var channel = r.U16BE();
        r.U8(); // dataPriority + segmentation
        var length = ReadPerLength(ref r);
        return (channel, r.Bytes(Math.Min(length, r.Remaining)).ToArray());
    }

    /// <summary>MCS Send Data Indication.</summary>
    public static byte[] SendDataIndication(ushort channelId, ReadOnlySpan<byte> data)
    {
        var w = new ByteWriter(data.Length + 8);
        w.U8(0x68).U16BE(1006).U16BE(channelId).U8(0x70);
        WritePerLength(w, data.Length);
        w.Bytes(data);
        return X224Data(w.Span);
    }

    // --- Share control / data headers (slow-path) ---

    public const int PduTypeDemandActive = 0x1;
    public const int PduTypeConfirmActive = 0x3;
    public const int PduTypeDeactivateAll = 0x6;
    public const int PduTypeData = 0x7;

    public const byte PduType2Update = 0x02;
    public const byte PduType2Control = 0x14;
    public const byte PduType2Input = 0x1C;
    public const byte PduType2Synchronize = 0x1F;
    public const byte PduType2RefreshRect = 0x21;
    public const byte PduType2SuppressOutput = 0x23;
    public const byte PduType2ShutdownRequest = 0x24;
    public const byte PduType2FontList = 0x27;
    public const byte PduType2FontMap = 0x28;

    public static byte[] ShareControl(int pduType, ReadOnlySpan<byte> body)
    {
        var w = new ByteWriter(body.Length + 6);
        w.U16(body.Length + 6).U16(pduType | 0x10).U16(ServerChannelId).Bytes(body);
        return SendDataIndication(IoChannelId, w.Span);
    }

    public static byte[] ShareData(byte pduType2, ReadOnlySpan<byte> payload)
    {
        var w = new ByteWriter(payload.Length + 12);
        w.U32(ShareId).U8(0).U8(1).U16(payload.Length + 4).U8(pduType2).U8(0).U16(0).Bytes(payload);
        return ShareControl(PduTypeData, w.Span);
    }

    /// <summary>License Error PDU with STATUS_VALID_CLIENT: the server does not require licensing.</summary>
    public static byte[] LicenseValidClient() => SendDataIndication(IoChannelId,
        [0x80, 0x00, 0x00, 0x00, 0xFF, 0x03, 0x10, 0x00, 0x07, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00]);

    public static byte[] DeactivateAll()
    {
        var w = new ByteWriter();
        w.U32(ShareId).U16(1).U8(0);
        return ShareControl(PduTypeDeactivateAll, w.Span);
    }
}
