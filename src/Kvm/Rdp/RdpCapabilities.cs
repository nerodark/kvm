using System.Text;

namespace Kvm.Rdp;

/// <summary>
/// RemoteFX as offered by the client: the codec id it assigned, whether it only supports RLGR1, and whether it is
/// the image variant (every message is self-contained), the only one that current versions of mstsc support.
/// </summary>
public sealed record ClientRfx(byte CodecId, bool Rlgr1, bool ImageMode);

public sealed record ClientCapabilities(
    bool FastPathOutput,
    uint MultifragmentMaxRequestSize,
    ushort ColorDepth,
    uint SurfaceCommands,
    ClientRfx? Rfx)
{
    /// <summary>The surface bits command to use (CMDTYPE_SET_SURFACE_BITS or CMDTYPE_STREAM_SURFACE_BITS), if any.</summary>
    public int? SurfaceBitsCommand =>
        (SurfaceCommands & RdpCapabilities.SurfaceSetBits) != 0 ? 1
        : (SurfaceCommands & RdpCapabilities.SurfaceStreamBits) != 0 ? 6
        : null;
}

/// <summary>Capability sets exchanged during the capabilities exchange phase (MS-RDPBCGR 2.2.7).</summary>
public static class RdpCapabilities
{
    public const uint SurfaceSetBits = 0x02;
    public const uint SurfaceStreamBits = 0x40;

    /// <summary>CODEC_GUID_REMOTEFX {76772F12-BD72-4463-AFB3-B73C9C6F7886}.</summary>
    private static readonly byte[] RemoteFxGuid =
        [0x12, 0x2F, 0x77, 0x76, 0x72, 0xBD, 0x63, 0x44, 0xAF, 0xB3, 0xB7, 0x3C, 0x9C, 0x6F, 0x78, 0x86];

    /// <summary>CODEC_GUID_IMAGE_REMOTEFX {2744CCD4-9D8A-4E74-803C-0ECBEEA19C54}.</summary>
    private static readonly byte[] ImageRemoteFxGuid =
        [0xD4, 0xCC, 0x44, 0x27, 0x8A, 0x9D, 0x74, 0x4E, 0x80, 0x3C, 0x0E, 0xCB, 0xEE, 0xA1, 0x9C, 0x54];

    private const ushort GeneralExtraFlags =
        0x0001 | // FASTPATH_OUTPUT_SUPPORTED
        0x0004 | // LONG_CREDENTIALS_SUPPORTED
        0x0400;  // NO_BITMAP_COMPRESSION_HDR

    private const ushort InputFlags =
        0x0001 | // INPUT_FLAG_SCANCODES
        0x0004 | // INPUT_FLAG_MOUSEX
        0x0008 | // INPUT_FLAG_FASTPATH_INPUT
        0x0010 | // INPUT_FLAG_UNICODE
        0x0020;  // INPUT_FLAG_FASTPATH_INPUT2

    /// <summary>Builds the Demand Active PDU announcing a desktop of the given size at 32 bpp.</summary>
    public static byte[] DemandActive(int width, int height)
    {
        var caps = new ByteWriter();
        var count = 0;

        void Cap(ushort type, Action<ByteWriter> body)
        {
            var b = new ByteWriter();
            body(b);
            caps.U16(type).U16(b.Length + 4).Bytes(b.Span);
            count++;
        }

        Cap(1, b => b.U16(1).U16(3).U16(0x0200).U16(0).U16(0).U16(GeneralExtraFlags).U16(0).U16(0).U16(0).U8(1).U8(1)); // General
        Cap(2, b => b.U16(32).U16(1).U16(1).U16(1).U16(width).U16(height).U16(0).U16(1).U16(1).U8(0).U8(0).U16(1).U16(0)); // Bitmap
        Cap(3, b => b.Zeros(16).U32(0).U16(1).U16(20).U16(0).U16(1).U16(0).U16(0x2A).Zeros(32).U16(0).U16(0).U32(0).U32(230400).U16(0).U16(0).U16(0).U16(0)); // Order (no orders)
        Cap(8, b => b.U16(1).U16(25).U16(25)); // Pointer
        Cap(13, b => b.U16(InputFlags).U16(0).U32(0).U32(0).U32(0).U32(0).Zeros(64)); // Input
        Cap(14, b => b.U16(1).U16(0)); // Font
        Cap(9, b => b.U16(RdpProtocol.ServerChannelId).U16(0)); // Share
        Cap(20, b => b.U32(0).U32(1600)); // Virtual channel
        Cap(26, b => b.U32(0x3FFFFF)); // Multifragment update
        Cap(28, b => b.U32(SurfaceSetBits | SurfaceStreamBits).U32(0)); // Surface commands
        Cap(29, b => b.U8(2).Bytes(RemoteFxGuid).U8(0).U16(4).U32(0).Bytes(ImageRemoteFxGuid).U8(0).U16(4).U32(0)); // Bitmap codecs: RemoteFX

        var w = new ByteWriter();
        w.U32(RdpProtocol.ShareId).U16(4).U16(caps.Length + 4).Bytes("RDP\0"u8).U16(count).U16(0).Bytes(caps.Span).U32(0);
        return RdpProtocol.ShareControl(RdpProtocol.PduTypeDemandActive, w.Span);
    }

    /// <summary>Extracts the few client capabilities the server acts on from a Confirm Active PDU body.</summary>
    public static ClientCapabilities ParseConfirmActive(ReadOnlySpan<byte> body)
    {
        var r = new ByteReader(body);
        r.U32(); // shareId
        r.U16(); // originatorId
        var sourceLength = r.U16();
        r.U16(); // lengthCombinedCapabilities
        r.Skip(sourceLength);
        var count = r.U16();
        r.U16(); // pad

        var fastPath = false;
        uint maxRequest = 0;
        ushort colorDepth = 32;
        uint surfaceCommands = 0;
        ClientRfx? rfx = null;
        for (var i = 0; i < count && r.Remaining >= 4; i++)
        {
            var type = r.U16();
            var length = r.U16();
            if (length < 4)
            {
                break;
            }

            var cap = new ByteReader(r.Bytes(Math.Min(length - 4, r.Remaining)));
            switch (type)
            {
                case 1 when cap.Remaining >= 12:
                    cap.Skip(10);
                    fastPath = (cap.U16() & 0x0001) != 0;
                    break;
                case 2 when cap.Remaining >= 2:
                    colorDepth = cap.U16();
                    break;
                case 26 when cap.Remaining >= 4:
                    maxRequest = cap.U32();
                    break;
                case 28 when cap.Remaining >= 4:
                    surfaceCommands = cap.U32();
                    break;
                case 29:
                    rfx = ParseBitmapCodecs(cap.Rest);
                    break;
            }
        }

        return new ClientCapabilities(fastPath, maxRequest, colorDepth, surfaceCommands, rfx);
    }

    private static ClientRfx? ParseBitmapCodecs(ReadOnlySpan<byte> data)
    {
        var r = new ByteReader(data);
        var count = r.U8();
        ClientRfx? rfx = null;
        for (var i = 0; i < count && r.Remaining >= 19; i++)
        {
            var guid = r.Bytes(16);
            var isImage = guid.SequenceEqual(ImageRemoteFxGuid);
            var isVideo = guid.SequenceEqual(RemoteFxGuid);
            var codecId = r.U8();
            var properties = new ByteReader(r.Bytes(r.U16()));
            if (isImage || (isVideo && rfx is null))
            {
                rfx = ParseRemoteFx(codecId, properties, isImage) ?? rfx;
            }
        }

        return rfx;
    }

    /// <summary>TS_RFX_CLNT_CAPS_CONTAINER (MS-RDPRFX 2.2.1.1).</summary>
    private static ClientRfx? ParseRemoteFx(byte codecId, ByteReader r, bool imageMode)
    {
        r.Skip(12 + 8); // container length, capture flags, capsLength, TS_RFX_CAPS
        r.Skip(6 + 1 + 2); // TS_RFX_CAPSET: block type and length, codecId, capset type
        var count = r.U16();
        var length = r.U16();
        bool rlgr1 = false, rlgr3 = false;
        for (var i = 0; i < count && r.Remaining >= length; i++)
        {
            var icap = new ByteReader(r.Bytes(length));
            icap.Skip(7); // version, tile size, flags, colour conversion, transform
            var entropy = icap.U8();
            rlgr1 |= entropy == 1;
            rlgr3 |= entropy == 4;
        }

        return rlgr1 || rlgr3 ? new ClientRfx(codecId, !rlgr3, imageMode) : null;
    }

    /// <summary>Server Synchronize, Control (cooperate / granted) and Font Map PDUs of the connection finalization.</summary>
    public static byte[] Synchronize() => RdpProtocol.ShareData(RdpProtocol.PduType2Synchronize,
        new ByteWriter().U16(1).U16(RdpProtocol.ServerChannelId).Span);

    public static byte[] ControlCooperate() => RdpProtocol.ShareData(RdpProtocol.PduType2Control,
        new ByteWriter().U16(4).U16(0).U32(0).Span);

    public static byte[] ControlGranted() => RdpProtocol.ShareData(RdpProtocol.PduType2Control,
        new ByteWriter().U16(2).U16(RdpProtocol.ServerChannelId).U32(RdpProtocol.ServerChannelId).Span);

    public static byte[] FontMap() => RdpProtocol.ShareData(RdpProtocol.PduType2FontMap,
        new ByteWriter().U16(0).U16(0).U16(3).U16(4).Span);

    public static string DescribeClient(ClientCoreData? core) =>
        core is null ? "unknown client" : $"{core.ClientName} ({core.DesktopWidth}x{core.DesktopHeight})";

    internal static string Ascii(ReadOnlySpan<byte> bytes) => Encoding.ASCII.GetString(bytes);
}
