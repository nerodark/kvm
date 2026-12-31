using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Kvm.Rdp.Rfx;

/// <summary>RLGR entropy coder (MS-RDPRFX 3.1.8.1.7.3): adaptive run-length / Golomb-Rice coding of coefficients.</summary>
public static class RlgrEncoder
{
    private const int KpMax = 80;
    private const int Lsgr = 3;
    private const int UpGr = 4;
    private const int DnGr = 6;
    private const int UqGr = 3;
    private const int DqGr = 3;

    /// <summary>Encodes the coefficients at the start of <paramref name="output"/> and returns the number of bytes written.</summary>
    public static int Encode(ReadOnlySpan<short> data, Span<byte> output, bool rlgr1)
    {
        var bits = new BitWriter(output);
        int k = 1, kp = 1 << Lsgr, kr = 1, krp = 1 << Lsgr;
        var index = 0;
        while (index < data.Length)
        {
            if (k != 0)
            {
                // Run-length mode: a run of zeros, then one non-zero value (or the last value of the block).
                var end = SkipZeros(data, index);
                if (end == data.Length)
                {
                    end--;
                }

                var zeros = end - index;
                int input = data[end];
                index = end + 1;

                while (zeros >= 1 << k)
                {
                    bits.Write(0, 1);
                    zeros -= 1 << k;
                    kp = Math.Min(kp + UpGr, KpMax);
                    k = kp >> Lsgr;
                }

                bits.Write(1, 1);
                bits.Write((uint)zeros, k);

                var magnitude = Math.Abs(input);
                bits.Write(input < 0 ? 1u : 0u, 1);
                CodeGr(ref bits, ref krp, ref kr, magnitude != 0 ? (uint)(magnitude - 1) : 0);
                kp = Math.Max(kp - DnGr, 0);
                k = kp >> Lsgr;
            }
            else if (rlgr1)
            {
                var value = TwoMagnitudeSign(data[index++]);
                CodeGr(ref bits, ref krp, ref kr, value);
                kp = value == 0 ? Math.Min(kp + UqGr, KpMax) : Math.Max(kp - DqGr, 0);
                k = kp >> Lsgr;
            }
            else
            {
                var first = TwoMagnitudeSign(data[index++]);
                var second = index < data.Length ? TwoMagnitudeSign(data[index++]) : 0;
                var sum = first + second;
                CodeGr(ref bits, ref krp, ref kr, sum);
                bits.Write(first, 32 - BitOperations.LeadingZeroCount(sum));
                if (first != 0 && second != 0)
                {
                    kp = Math.Max(kp - 2 * DqGr, 0);
                }
                else if (sum == 0)
                {
                    kp = Math.Min(kp + 2 * UqGr, KpMax);
                }

                k = kp >> Lsgr;
            }
        }

        return bits.Finish();
    }

    private static uint TwoMagnitudeSign(int value) => value >= 0 ? (uint)value << 1 : ((uint)-value << 1) - 1;

    /// <summary>Index of the first non-zero value at or after <paramref name="start"/> (or the length).</summary>
    private static int SkipZeros(ReadOnlySpan<short> data, int start)
    {
        ref var origin = ref MemoryMarshal.GetReference(data);
        while (start < data.Length)
        {
            if (data[start] != 0)
            {
                return start;
            }

            start++;
            while (start + Vector128<short>.Count <= data.Length &&
                   Vector128.LoadUnsafe(ref origin, (nuint)start) == Vector128<short>.Zero)
            {
                start += Vector128<short>.Count;
            }
        }

        return start;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CodeGr(ref BitWriter bits, ref int krp, ref int kr, uint value)
    {
        var quotient = (int)(value >> kr);
        bits.WriteOnesThenZero(quotient);
        bits.Write(value & ((1u << kr) - 1), kr);
        if (quotient == 0)
        {
            krp = Math.Max(krp - 2, 0);
        }
        else if (quotient > 1)
        {
            krp = Math.Min(krp + quotient, KpMax);
        }

        kr = krp >> Lsgr;
    }

    private ref struct BitWriter(Span<byte> output)
    {
        private readonly Span<byte> _output = output;
        private ulong _accumulator;
        private int _count;
        private int _position;

        /// <summary>Appends the low <paramref name="bitCount"/> (0..32) bits, most significant first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(uint value, int bitCount)
        {
            _accumulator = (_accumulator << bitCount) | value;
            _count += bitCount;
            if (_count >= 32)
            {
                _count -= 32;
                BinaryPrimitives.WriteUInt32BigEndian(_output[_position..], (uint)(_accumulator >> _count));
                _position += 4;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteOnesThenZero(int ones)
        {
            while (ones >= 31)
            {
                Write(0x7FFFFFFF, 31);
                ones -= 31;
            }

            Write((1u << (ones + 1)) - 2, ones + 1);
        }

        public int Finish()
        {
            while (_count > 0)
            {
                _output[_position++] = _count >= 8 ? (byte)(_accumulator >> (_count - 8)) : (byte)(_accumulator << (8 - _count));
                _count -= 8;
            }

            return _position;
        }
    }
}
