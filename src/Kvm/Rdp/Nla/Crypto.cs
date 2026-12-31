using System.Buffers.Binary;
using System.Numerics;

namespace Kvm.Rdp.Nla;

/// <summary>MD4 (RFC 1320), needed for the NTLM NT hash; .NET does not provide it.</summary>
public static class Md4
{
    public static byte[] Hash(ReadOnlySpan<byte> data)
    {
        uint a = 0x67452301, b = 0xEFCDAB89, c = 0x98BADCFE, d = 0x10325476;
        var paddedLength = ((data.Length + 8) / 64 + 1) * 64;
        var message = new byte[paddedLength];
        data.CopyTo(message);
        message[data.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(message.AsSpan(paddedLength - 8), (ulong)data.Length * 8);

        var x = new uint[16];
        for (var offset = 0; offset < paddedLength; offset += 64)
        {
            for (var i = 0; i < 16; i++)
            {
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(offset + i * 4));
            }

            uint aa = a, bb = b, cc = c, dd = d;

            static uint F(uint x, uint y, uint z) => (x & y) | (~x & z);
            static uint G(uint x, uint y, uint z) => (x & y) | (x & z) | (y & z);
            static uint H(uint x, uint y, uint z) => x ^ y ^ z;

            foreach (var i in new[] { 0, 4, 8, 12 })
            {
                a = BitOperations.RotateLeft(a + F(b, c, d) + x[i], 3);
                d = BitOperations.RotateLeft(d + F(a, b, c) + x[i + 1], 7);
                c = BitOperations.RotateLeft(c + F(d, a, b) + x[i + 2], 11);
                b = BitOperations.RotateLeft(b + F(c, d, a) + x[i + 3], 19);
            }

            foreach (var i in new[] { 0, 1, 2, 3 })
            {
                a = BitOperations.RotateLeft(a + G(b, c, d) + x[i] + 0x5A827999, 3);
                d = BitOperations.RotateLeft(d + G(a, b, c) + x[i + 4] + 0x5A827999, 5);
                c = BitOperations.RotateLeft(c + G(d, a, b) + x[i + 8] + 0x5A827999, 9);
                b = BitOperations.RotateLeft(b + G(c, d, a) + x[i + 12] + 0x5A827999, 13);
            }

            foreach (var i in new[] { 0, 2, 1, 3 })
            {
                a = BitOperations.RotateLeft(a + H(b, c, d) + x[i] + 0x6ED9EBA1, 3);
                d = BitOperations.RotateLeft(d + H(a, b, c) + x[i + 8] + 0x6ED9EBA1, 9);
                c = BitOperations.RotateLeft(c + H(d, a, b) + x[i + 4] + 0x6ED9EBA1, 11);
                b = BitOperations.RotateLeft(b + H(c, d, a) + x[i + 12] + 0x6ED9EBA1, 15);
            }

            a += aa;
            b += bb;
            c += cc;
            d += dd;
        }

        var hash = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(hash, a);
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(8), c);
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(12), d);
        return hash;
    }
}

/// <summary>RC4 stream cipher (stateful), used by NTLM key exchange and sealing; .NET does not provide it.</summary>
public sealed class Rc4
{
    private readonly byte[] _s = new byte[256];
    private int _i;
    private int _j;

    public Rc4(ReadOnlySpan<byte> key)
    {
        for (var i = 0; i < 256; i++)
        {
            _s[i] = (byte)i;
        }

        var j = 0;
        for (var i = 0; i < 256; i++)
        {
            j = (j + _s[i] + key[i % key.Length]) & 0xFF;
            (_s[i], _s[j]) = (_s[j], _s[i]);
        }
    }

    public byte[] Transform(ReadOnlySpan<byte> input)
    {
        var output = new byte[input.Length];
        for (var k = 0; k < input.Length; k++)
        {
            _i = (_i + 1) & 0xFF;
            _j = (_j + _s[_i]) & 0xFF;
            (_s[_i], _s[_j]) = (_s[_j], _s[_i]);
            output[k] = (byte)(input[k] ^ _s[(_s[_i] + _s[_j]) & 0xFF]);
        }

        return output;
    }
}

