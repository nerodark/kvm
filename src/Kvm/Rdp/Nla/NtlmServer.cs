using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Kvm.Rdp.Nla;

/// <summary>
/// Server side of NTLMv2 (MS-NLMP) as used inside CredSSP: issues the CHALLENGE, verifies the client's
/// NTLMv2 response against the configured password and derives the sealing/signing keys.
/// </summary>
public sealed class NtlmServer(string expectedUser, string password, string computerName = "KVM")
{
    private const uint FlagUnicode = 0x00000001;
    private const uint FlagRequestTarget = 0x00000004;
    private const uint FlagSign = 0x00000010;
    private const uint FlagSeal = 0x00000020;
    private const uint FlagNtlm = 0x00000200;
    private const uint FlagAlwaysSign = 0x00008000;
    private const uint FlagTargetTypeServer = 0x00020000;
    private const uint FlagExtendedSessionSecurity = 0x00080000;
    private const uint FlagTargetInfo = 0x00800000;
    private const uint FlagVersion = 0x02000000;
    private const uint Flag128 = 0x20000000;
    private const uint FlagKeyExchange = 0x40000000;
    private const uint Flag56 = 0x80000000;

    private static readonly byte[] Signature = "NTLMSSP\0"u8.ToArray();

    private byte[] _serverChallenge = [];
    private uint _flags;
    private Rc4? _clientSeal;
    private Rc4? _serverSeal;
    private byte[] _clientSigningKey = [];
    private byte[] _serverSigningKey = [];
    private uint _clientSequence;
    private uint _serverSequence;

    public string? AuthenticatedUser { get; private set; }

    public string? AuthenticatedDomain { get; private set; }

    /// <summary>Allows tests to use a fixed challenge.</summary>
    public byte[]? FixedChallenge { get; init; }

    public byte[] CreateChallenge(ReadOnlySpan<byte> negotiateMessage)
    {
        if (negotiateMessage.Length < 16 || !negotiateMessage[..8].SequenceEqual(Signature) || BinaryPrimitives.ReadUInt32LittleEndian(negotiateMessage[8..]) != 1)
        {
            throw new RdpProtocolException("Invalid NTLM NEGOTIATE message");
        }

        var clientFlags = BinaryPrimitives.ReadUInt32LittleEndian(negotiateMessage[12..]);
        const uint required = FlagUnicode | FlagRequestTarget | FlagNtlm | FlagAlwaysSign | FlagTargetTypeServer |
                              FlagExtendedSessionSecurity | FlagTargetInfo | FlagVersion;
        _flags = required | (clientFlags & (FlagSign | FlagSeal | Flag128 | FlagKeyExchange | Flag56));
        _serverChallenge = FixedChallenge ?? RandomNumberGenerator.GetBytes(8);

        var targetName = Encoding.Unicode.GetBytes(computerName);
        var targetInfo = new ByteWriter();
        void AvPair(ushort id, ReadOnlySpan<byte> value) => targetInfo.U16(id).U16(value.Length).Bytes(value);
        AvPair(2, Encoding.Unicode.GetBytes(computerName)); // MsvAvNbDomainName
        AvPair(1, Encoding.Unicode.GetBytes(computerName)); // MsvAvNbComputerName
        AvPair(4, Encoding.Unicode.GetBytes(computerName.ToLowerInvariant())); // MsvAvDnsDomainName
        AvPair(3, Encoding.Unicode.GetBytes(computerName.ToLowerInvariant())); // MsvAvDnsComputerName
        var timestamp = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(timestamp, DateTime.UtcNow.ToFileTimeUtc());
        AvPair(7, timestamp); // MsvAvTimestamp
        AvPair(0, []); // MsvAvEOL

        const int headerLength = 56;
        var w = new ByteWriter();
        w.Bytes(Signature).U32(2);
        w.U16(targetName.Length).U16(targetName.Length).U32(headerLength);
        w.U32(_flags).Bytes(_serverChallenge).Zeros(8);
        w.U16(targetInfo.Length).U16(targetInfo.Length).U32((uint)(headerLength + targetName.Length));
        w.U8(6).U8(1).U16(7601).Zeros(3).U8(0x0F); // Version 6.1.7601, NTLMSSP_REVISION_W2K3
        w.Bytes(targetName).Bytes(targetInfo.Span);
        return w.ToArray();
    }

    private static ReadOnlySpan<byte> Field(ReadOnlySpan<byte> message, int offset)
    {
        var length = BinaryPrimitives.ReadUInt16LittleEndian(message[offset..]);
        var start = (int)BinaryPrimitives.ReadUInt32LittleEndian(message[(offset + 4)..]);
        if (start + length > message.Length)
        {
            throw new RdpProtocolException("NTLM field out of range");
        }

        return message.Slice(start, length);
    }

    /// <summary>NTOWFv2 (MS-NLMP 3.3.2): HMAC_MD5(MD4(UNICODE(password)), UNICODE(UPPER(user) + domain)).</summary>
    public static byte[] NtOwfV2(string password, string user, string domain) =>
        HMACMD5.HashData(Md4.Hash(Encoding.Unicode.GetBytes(password)), Encoding.Unicode.GetBytes(user.ToUpperInvariant() + domain));

    /// <summary>Verifies the AUTHENTICATE message. Returns false when the user or password is wrong.</summary>
    public bool Authenticate(ReadOnlySpan<byte> message)
    {
        if (message.Length < 64 || !message[..8].SequenceEqual(Signature) || BinaryPrimitives.ReadUInt32LittleEndian(message[8..]) != 3)
        {
            throw new RdpProtocolException("Invalid NTLM AUTHENTICATE message");
        }

        var ntResponse = Field(message, 20);
        var domain = Encoding.Unicode.GetString(Field(message, 28));
        var user = Encoding.Unicode.GetString(Field(message, 36));
        var encryptedSessionKey = Field(message, 52);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(message[60..]);

        if (ntResponse.Length < 48 || !string.Equals(user, expectedUser, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var responseKey = NtOwfV2(password, user, domain);
        var temp = ntResponse[16..];
        byte[] challengeAndTemp = [.. _serverChallenge, .. temp];
        var proof = HMACMD5.HashData(responseKey, challengeAndTemp);
        if (!CryptographicOperations.FixedTimeEquals(proof, ntResponse[..16]))
        {
            return false;
        }

        var sessionBaseKey = HMACMD5.HashData(responseKey, proof);
        var exportedSessionKey = (flags & FlagKeyExchange) != 0 && encryptedSessionKey.Length == 16
            ? new Rc4(sessionBaseKey).Transform(encryptedSessionKey)
            : sessionBaseKey;

        _clientSigningKey = MD5.HashData([.. exportedSessionKey, .. "session key to client-to-server signing key magic constant\0"u8]);
        _serverSigningKey = MD5.HashData([.. exportedSessionKey, .. "session key to server-to-client signing key magic constant\0"u8]);
        _clientSeal = new Rc4(MD5.HashData([.. exportedSessionKey, .. "session key to client-to-server sealing key magic constant\0"u8]));
        _serverSeal = new Rc4(MD5.HashData([.. exportedSessionKey, .. "session key to server-to-client sealing key magic constant\0"u8]));
        AuthenticatedUser = user;
        AuthenticatedDomain = domain;
        return true;
    }

    /// <summary>GSS_UnwrapEx of a client token (16-byte signature followed by the sealed message).</summary>
    public byte[] Unseal(ReadOnlySpan<byte> token)
    {
        if (_clientSeal is null || token.Length < 16)
        {
            throw new RdpProtocolException("NTLM security context not established");
        }

        var plain = _clientSeal.Transform(token[16..]);
        var checksum = _clientSeal.Transform(token.Slice(4, 8));
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(token[12..]);
        if (sequence != _clientSequence++)
        {
            throw new RdpProtocolException("NTLM sequence number mismatch");
        }

        var expected = Mac(_clientSigningKey, sequence, plain);
        if (!CryptographicOperations.FixedTimeEquals(checksum, expected))
        {
            throw new RdpProtocolException("NTLM message signature mismatch");
        }

        return plain;
    }

    /// <summary>GSS_WrapEx of a server message.</summary>
    public byte[] Seal(ReadOnlySpan<byte> message)
    {
        if (_serverSeal is null)
        {
            throw new RdpProtocolException("NTLM security context not established");
        }

        var sequence = _serverSequence++;
        var cipher = _serverSeal.Transform(message);
        var checksum = _serverSeal.Transform(Mac(_serverSigningKey, sequence, message));
        var w = new ByteWriter(16 + message.Length);
        w.U32(1).Bytes(checksum).U32(sequence).Bytes(cipher);
        return w.ToArray();
    }

    private static byte[] Mac(byte[] signingKey, uint sequence, ReadOnlySpan<byte> message)
    {
        var seq = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(seq, sequence);
        byte[] data = [.. seq, .. message];
        return HMACMD5.HashData(signingKey, data)[..8];
    }
}
