using System.Buffers.Text;
using System.Text.Json;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>Moves a ceremony's JSON between the library's types and the request and response bodies.</summary>
internal static class PasskeyJson
{
    /// <summary>The longest credential body a finish call may carry. An attestation object is a few kilobytes.</summary>
    public const int MaxCredentialChars = 32 * 1024;

    /// <summary>The library's own JSON as an element a response can carry.</summary>
    public static JsonElement Element(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>The browser's credential as the library's type, or null when it is not one.</summary>
    public static T? Credential<T>(JsonElement credential) where T : class
    {
        if (credential.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return credential.Deserialize<T>();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the exception is the library or the decoder refusing what a client sent, as opposed to
    /// something of ours failing. The first is an answer to the caller, the second is a server error.
    /// </summary>
    public static bool IsBadInput(Exception ex) =>
        ex is Fido2NetLib.Fido2VerificationException or System.Security.Cryptography.CryptographicException
            or FormatException or ArgumentException or JsonException or InvalidOperationException or KeyNotFoundException;

    public static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

    public static byte[]? Decode(string? text)
    {
        try
        {
            return string.IsNullOrEmpty(text) ? null : Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The user handle a passkey is registered with: the account id, which says nothing about the person.</summary>
    public static byte[] UserHandle(Guid userId) => userId.ToByteArray();
}
