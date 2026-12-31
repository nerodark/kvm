using System.Formats.Asn1;
using System.Security.Cryptography;

namespace Kvm.Rdp.Nla;

/// <summary>TSRequest (MS-CSSP 2.2.1) fields used by the server.</summary>
public sealed record TsRequest(int Version, byte[]? NegoToken, byte[]? AuthInfo, byte[]? PubKeyAuth, int? ErrorCode, byte[]? ClientNonce);

/// <summary>Server side of CredSSP (Network Level Authentication) over an established TLS stream.</summary>
public static class CredSsp
{
    public const int ServerVersion = 6;
    public const int StatusLogonFailure = unchecked((int)0xC000006D);

    private static Asn1Tag Ctx(int n) => new(TagClass.ContextSpecific, n, isConstructed: true);

    public static byte[] Encode(TsRequest request)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            using (w.PushSequence(Ctx(0)))
            {
                w.WriteInteger(request.Version);
            }

            if (request.NegoToken is { } token)
            {
                using (w.PushSequence(Ctx(1)))
                using (w.PushSequence())
                using (w.PushSequence())
                using (w.PushSequence(Ctx(0)))
                {
                    w.WriteOctetString(token);
                }
            }

            WriteOctets(w, 2, request.AuthInfo);
            WriteOctets(w, 3, request.PubKeyAuth);
            if (request.ErrorCode is { } error)
            {
                using (w.PushSequence(Ctx(4)))
                {
                    w.WriteInteger(error);
                }
            }

            WriteOctets(w, 5, request.ClientNonce);
        }

        return w.Encode();

        static void WriteOctets(AsnWriter w, int tag, byte[]? value)
        {
            if (value is null)
            {
                return;
            }

            using (w.PushSequence(Ctx(tag)))
            {
                w.WriteOctetString(value);
            }
        }
    }

    public static TsRequest Decode(ReadOnlyMemory<byte> data)
    {
        var outer = new AsnReader(data, AsnEncodingRules.BER).ReadSequence();
        int version = 0;
        byte[]? negoToken = null, authInfo = null, pubKeyAuth = null, nonce = null;
        int? errorCode = null;
        while (outer.HasData)
        {
            var tag = outer.PeekTag();
            var field = outer.ReadSequence(tag);
            switch (tag.TagValue)
            {
                case 0:
                    version = (int)field.ReadInteger();
                    break;
                case 1:
                {
                    var tokens = field.ReadSequence();
                    if (tokens.HasData)
                    {
                        negoToken = tokens.ReadSequence().ReadSequence(Ctx(0)).ReadOctetString();
                    }

                    break;
                }

                case 2:
                    authInfo = field.ReadOctetString();
                    break;
                case 3:
                    pubKeyAuth = field.ReadOctetString();
                    break;
                case 4:
                    errorCode = (int)field.ReadInteger();
                    break;
                case 5:
                    nonce = field.ReadOctetString();
                    break;
            }
        }

        return new TsRequest(version, negoToken, authInfo, pubKeyAuth, errorCode, nonce);
    }

    /// <summary>Reads one DER TLV (a TSRequest) from the stream.</summary>
    public static async Task<byte[]> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, cancellationToken);
        if (header[0] != 0x30)
        {
            throw new RdpProtocolException("Expected a CredSSP TSRequest");
        }

        int length;
        byte[] lengthBytes = [];
        if (header[1] < 0x80)
        {
            length = header[1];
        }
        else
        {
            var count = header[1] & 0x7F;
            if (count is 0 or > 3)
            {
                throw new RdpProtocolException("Invalid TSRequest length");
            }

            lengthBytes = new byte[count];
            await stream.ReadExactlyAsync(lengthBytes, cancellationToken);
            length = 0;
            foreach (var b in lengthBytes)
            {
                length = (length << 8) | b;
            }
        }

        if (length > 64 * 1024)
        {
            throw new RdpProtocolException("TSRequest too large");
        }

        var message = new byte[2 + lengthBytes.Length + length];
        header.CopyTo(message, 0);
        lengthBytes.CopyTo(message, 2);
        await stream.ReadExactlyAsync(message.AsMemory(2 + lengthBytes.Length), cancellationToken);
        return message;
    }

    /// <summary>
    /// Runs the CredSSP exchange. Returns the authenticated user name, or null if authentication failed
    /// (an error TSRequest has then already been sent to the client).
    /// </summary>
    public static async Task<string?> AuthenticateAsync(Stream stream, byte[] subjectPublicKey, string user, string password, CancellationToken cancellationToken)
    {
        var ntlm = new NtlmServer(user, password);

        var negotiate = Decode(await ReadMessageAsync(stream, cancellationToken));
        var version = Math.Min(negotiate.Version, ServerVersion);
        var challenge = ntlm.CreateChallenge(negotiate.NegoToken ?? throw new RdpProtocolException("CredSSP: missing NTLM NEGOTIATE"));
        await stream.WriteAsync(Encode(new TsRequest(version, challenge, null, null, null, null)), cancellationToken);

        var authenticate = Decode(await ReadMessageAsync(stream, cancellationToken));
        if (authenticate.NegoToken is null || !ntlm.Authenticate(authenticate.NegoToken))
        {
            await stream.WriteAsync(Encode(new TsRequest(version, null, null, null, StatusLogonFailure, null)), cancellationToken);
            return null;
        }

        var clientPubKeyAuth = ntlm.Unseal(authenticate.PubKeyAuth ?? throw new RdpProtocolException("CredSSP: missing pubKeyAuth"));
        byte[] serverPubKeyAuth;
        if (version >= 5)
        {
            var nonce = authenticate.ClientNonce ?? throw new RdpProtocolException("CredSSP: missing client nonce");
            var expected = SHA256.HashData([.. "CredSSP Client-To-Server Binding Hash\0"u8, .. nonce, .. subjectPublicKey]);
            if (!CryptographicOperations.FixedTimeEquals(clientPubKeyAuth, expected))
            {
                throw new RdpProtocolException("CredSSP: public key binding mismatch");
            }

            serverPubKeyAuth = SHA256.HashData([.. "CredSSP Server-To-Client Binding Hash\0"u8, .. nonce, .. subjectPublicKey]);
        }
        else
        {
            if (!CryptographicOperations.FixedTimeEquals(clientPubKeyAuth, subjectPublicKey))
            {
                throw new RdpProtocolException("CredSSP: public key mismatch");
            }

            serverPubKeyAuth = (byte[])subjectPublicKey.Clone();
            serverPubKeyAuth[0]++;
        }

        await stream.WriteAsync(Encode(new TsRequest(version, null, null, ntlm.Seal(serverPubKeyAuth), null, null)), cancellationToken);

        // The client finally delegates its credentials (TSCredentials); decrypting validates the exchange.
        var credentials = Decode(await ReadMessageAsync(stream, cancellationToken));
        ntlm.Unseal(credentials.AuthInfo ?? throw new RdpProtocolException("CredSSP: missing authInfo"));

        return ntlm.AuthenticatedUser;
    }
}
