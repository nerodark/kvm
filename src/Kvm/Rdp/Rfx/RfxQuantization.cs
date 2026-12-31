namespace Kvm.Rdp.Rfx;

/// <summary>Quantization factors of the ten sub-bands (6 = finest, 15 = coarsest).</summary>
public sealed class RfxQuantization(int ll3, int lh3, int hl3, int hh3, int lh2, int hl2, int hh2, int lh1, int hl1, int hh1)
{
    /// <summary>Practically lossless: used for small updates and to sharpen the picture once it is still.</summary>
    public static readonly RfxQuantization Fine = new(6, 6, 6, 6, 6, 6, 6, 6, 6, 6);

    public static readonly RfxQuantization Standard = new(6, 6, 6, 6, 7, 7, 8, 8, 8, 9);

    /// <summary>For motion on slow links.</summary>
    public static readonly RfxQuantization Coarse = new(6, 7, 7, 7, 8, 8, 9, 10, 10, 11);

    /// <summary>All quantizations, in the order their indexes are used in a tile set.</summary>
    public static readonly RfxQuantization[] All = [Fine, Standard, Coarse];

    /// <summary>Shift of each sub-band, in the order they are stored in the coefficient buffer: HL1, LH1, HH1, HL2, ... LL3.</summary>
    internal readonly int[] Shifts = [hl1 - 1, lh1 - 1, hh1 - 1, hl2 - 1, lh2 - 1, hh2 - 1, hl3 - 1, lh3 - 1, hh3 - 1, ll3 - 1];

    /// <summary>TS_RFX_CODEC_QUANT: ten 4-bit factors, low nibble first.</summary>
    internal readonly byte[] Packed =
    [
        (byte)(ll3 | (lh3 << 4)), (byte)(hl3 | (hh3 << 4)), (byte)(lh2 | (hl2 << 4)), (byte)(hh2 | (lh1 << 4)), (byte)(hl1 | (hh1 << 4)),
    ];
}
