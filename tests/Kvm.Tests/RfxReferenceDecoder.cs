using Kvm.Rdp;

namespace Kvm.Tests;

/// <summary>Straightforward RemoteFX decoder (MS-RDPRFX 3.1.8.2), written independently of the encoder to validate it.</summary>
internal static class RfxReferenceDecoder
{
    private sealed class BitReader(byte[] data)
    {
        private int _position;

        public bool End => _position >= data.Length * 8;

        public int Bit()
        {
            var bit = End ? 0 : (data[_position >> 3] >> (7 - (_position & 7))) & 1;
            _position++;
            return bit;
        }

        public int Bits(int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
            {
                value = (value << 1) | Bit();
            }

            return value;
        }
    }

    public static short[] DecodeRlgr(byte[] data, int count, bool rlgr1)
    {
        var bits = new BitReader(data);
        var output = new List<int>();
        int k = 1, kp = 8, kr = 1, krp = 8;

        void UpdateK(int delta)
        {
            kp = Math.Clamp(kp + delta, 0, 80);
            k = kp >> 3;
        }

        int GolombRice()
        {
            var quotient = 0;
            while (bits.Bit() == 1)
            {
                quotient++;
            }

            var value = (quotient << kr) | bits.Bits(kr);
            if (quotient != 1)
            {
                krp = Math.Clamp(krp + (quotient == 0 ? -2 : quotient), 0, 80);
                kr = krp >> 3;
            }

            return value;
        }

        static int Signed(int value) => (value & 1) != 0 ? -((value + 1) >> 1) : value >> 1;

        while (output.Count < count && !bits.End)
        {
            if (k != 0)
            {
                while (bits.Bit() == 0)
                {
                    output.AddRange(new int[1 << k]);
                    UpdateK(4);
                }

                output.AddRange(new int[bits.Bits(k)]);
                var negative = bits.Bit() == 1;
                var magnitude = GolombRice() + 1;
                output.Add(negative ? -magnitude : magnitude);
                UpdateK(-6);
            }
            else if (rlgr1)
            {
                var value = GolombRice();
                output.Add(Signed(value));
                UpdateK(value == 0 ? 3 : -3);
            }
            else
            {
                var sum = GolombRice();
                var first = bits.Bits(sum == 0 ? 0 : (int)Math.Log2(sum) + 1);
                var second = sum - first;
                output.Add(Signed(first));
                output.Add(Signed(second));
                if (first != 0 && second != 0)
                {
                    UpdateK(-6);
                }
                else if (first == 0 && second == 0)
                {
                    UpdateK(6);
                }
            }
        }

        return [.. output.Concat(new int[count]).Take(count).Select(value => (short)value)];
    }

    /// <summary>Decodes one component of a tile to 64x64 samples (0..255); quant is LL3, LH3, HL3, HH3, LH2, HL2, HH2, LH1, HL1, HH1.</summary>
    public static double[] DecodeComponent(byte[] data, int[] quant, bool rlgr1)
    {
        var coefficients = DecodeRlgr(data, 4096, rlgr1).Select(value => (int)value).ToArray();
        for (var i = 4033; i < 4096; i++)
        {
            coefficients[i] += coefficients[i - 1];
        }

        int[] order = [8, 7, 9, 5, 4, 6, 2, 1, 3, 0]; // HL1, LH1, HH1, HL2, LH2, HH2, HL3, LH3, HH3, LL3
        var start = 0;
        for (var band = 0; band < 10; band++)
        {
            var length = band < 3 ? 1024 : band < 6 ? 256 : 64;
            for (var i = start; i < start + length; i++)
            {
                coefficients[i] <<= quant[order[band]] - 1;
            }

            start += length;
        }

        Inverse(coefficients, 3840, 8);
        Inverse(coefficients, 3072, 16);
        Inverse(coefficients, 0, 32);
        return [.. coefficients.Select(value => value / 32.0 + 128)];
    }

    private static void Inverse(int[] data, int offset, int half)
    {
        var size = half * 2;
        var area = half * half;
        var low = new int[area * 2];
        var high = new int[area * 2];
        for (var y = 0; y < half; y++)
        {
            Merge(n => data[offset + area * 3 + y * half + n], n => data[offset + y * half + n], half, (x, v) => low[y * size + x] = v);
            Merge(n => data[offset + area + y * half + n], n => data[offset + area * 2 + y * half + n], half, (x, v) => high[y * size + x] = v);
        }

        for (var x = 0; x < size; x++)
        {
            Merge(n => low[n * size + x], n => high[n * size + x], half, (y, v) => data[offset + y * size + x] = v);
        }
    }

    private static void Merge(Func<int, int> low, Func<int, int> high, int half, Action<int, int> store)
    {
        var even = new int[half + 1];
        for (var n = 0; n < half; n++)
        {
            even[n] = low(n) - ((high(Math.Max(n - 1, 0)) + high(n) + 1) >> 1);
        }

        even[half] = even[half - 1];
        for (var n = 0; n < half; n++)
        {
            store(2 * n, even[n]);
            store(2 * n + 1, (high(n) << 1) + ((even[n] + even[n + 1]) >> 1));
        }
    }
}
