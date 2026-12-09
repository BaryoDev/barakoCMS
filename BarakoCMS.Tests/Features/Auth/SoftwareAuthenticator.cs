using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BarakoCMS.Tests.Features.Auth;

/// <summary>
/// A WebAuthn authenticator in software, for tests: one EC P-256 key, an attestation of format none,
/// and assertions signed with ES256. It builds the bytes a browser hands back from
/// <c>navigator.credentials.create</c> and <c>get</c>, so the server verifies real structures with no
/// browser involved. The caller picks the origin, the relying party id and the signature counter, so a
/// test can send a wrong one.
/// </summary>
internal sealed class SoftwareAuthenticator : IDisposable
{
    private const byte UserPresent = 0x01;
    private const byte UserVerified = 0x04;
    private const byte AttestedCredentialData = 0x40;

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The credential id this authenticator reports, 32 random bytes.</summary>
    public byte[] CredentialId { get; }

    /// <summary>A new key. Give <paramref name="credentialId"/> to make a second key that claims an id another one holds.</summary>
    public SoftwareAuthenticator(byte[]? credentialId = null) => CredentialId = credentialId ?? RandomNumberGenerator.GetBytes(32);

    /// <summary>The user handle the server gave at registration, which an assertion returns.</summary>
    public byte[]? UserHandle { get; set; }

    public void Dispose() => _key.Dispose();

    /// <summary>The credential <c>navigator.credentials.create</c> returns for these options.</summary>
    public JsonElement Create(JsonElement options, string origin, string rpId, uint signCount = 0, bool userVerified = true)
    {
        UserHandle = Decode(options.GetProperty("user").GetProperty("id").GetString()!);
        var authData = AuthenticatorData(rpId, (byte)(UserPresent | (userVerified ? UserVerified : 0) | AttestedCredentialData), signCount, includeKey: true);
        var attestation = Cbor.Map(
            ("fmt", Cbor.Text("none")),
            ("attStmt", Cbor.EmptyMap),
            ("authData", Cbor.Bytes(authData)));
        var clientData = ClientData("webauthn.create", options.GetProperty("challenge").GetString()!, origin);

        return Json(new
        {
            id = Encode(CredentialId),
            rawId = Encode(CredentialId),
            type = "public-key",
            response = new
            {
                attestationObject = Encode(attestation),
                clientDataJSON = Encode(clientData),
                transports = new[] { "internal" },
            },
            clientExtensionResults = new { },
        });
    }

    /// <summary>The credential <c>navigator.credentials.get</c> returns for these options.</summary>
    public JsonElement Get(
        JsonElement options, string origin, string rpId, uint signCount, bool withUserHandle = true, bool userVerified = true)
    {
        var flags = UserPresent | (userVerified ? UserVerified : 0);
        var authData = AuthenticatorData(rpId, (byte)flags, signCount, includeKey: false);
        var clientData = ClientData("webauthn.get", options.GetProperty("challenge").GetString()!, origin);
        var signed = authData.Concat(SHA256.HashData(clientData)).ToArray();
        var signature = _key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        var response = new Dictionary<string, object>
        {
            ["authenticatorData"] = Encode(authData),
            ["signature"] = Encode(signature),
            ["clientDataJSON"] = Encode(clientData),
        };
        if (withUserHandle && UserHandle is not null)
        {
            response["userHandle"] = Encode(UserHandle);
        }

        return Json(new
        {
            id = Encode(CredentialId),
            rawId = Encode(CredentialId),
            type = "public-key",
            response,
            clientExtensionResults = new { },
        });
    }

    private byte[] AuthenticatorData(string rpId, byte flags, uint signCount, bool includeKey)
    {
        var data = new List<byte>();
        data.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        data.Add(flags);
        var counter = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(counter, signCount);
        data.AddRange(counter);

        if (includeKey)
        {
            data.AddRange(new byte[16]); // aaguid: none
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)CredentialId.Length);
            data.AddRange(length);
            data.AddRange(CredentialId);
            data.AddRange(CoseKey());
        }

        return [.. data];
    }

    /// <summary>The public key as a COSE_Key: EC2, ES256, P-256, x and y.</summary>
    private byte[] CoseKey()
    {
        var point = _key.ExportParameters(false).Q;
        return
        [
            0xA5,
            0x01, 0x02,
            0x03, 0x26,
            0x20, 0x01,
            0x21, .. Cbor.Bytes(point.X!),
            0x22, .. Cbor.Bytes(point.Y!),
        ];
    }

    private static byte[] ClientData(string type, string challenge, string origin) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin, crossOrigin = false });

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    public static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

    public static byte[] Decode(string text) => Base64Url.DecodeFromChars(text);

    /// <summary>The few CBOR forms an attestation object needs.</summary>
    private static class Cbor
    {
        public static readonly byte[] EmptyMap = [0xA0];

        public static byte[] Text(string value) => Head(3, Encoding.UTF8.GetBytes(value));

        public static byte[] Bytes(byte[] value) => Head(2, value);

        public static byte[] Map(params (string Key, byte[] Value)[] entries)
        {
            var result = new List<byte> { (byte)(0xA0 | entries.Length) };
            foreach (var (key, value) in entries)
            {
                result.AddRange(Text(key));
                result.AddRange(value);
            }

            return [.. result];
        }

        private static byte[] Head(int major, byte[] content)
        {
            var type = (byte)(major << 5);
            var head = content.Length switch
            {
                < 24 => new[] { (byte)(type | content.Length) },
                < 256 => new[] { (byte)(type | 24), (byte)content.Length },
                _ => new[] { (byte)(type | 25), (byte)(content.Length >> 8), (byte)content.Length },
            };
            return [.. head, .. content];
        }
    }
}
