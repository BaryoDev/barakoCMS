using barakoCMS.Models;
using Fido2NetLib;
using Fido2NetLib.Objects;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>The checks a passkey assertion goes through, for sign-in and for the second-factor answer.</summary>
internal static class PasskeyAssertion
{
    /// <summary>
    /// A counter that did not move forward means the credential was copied. Two zeros are an
    /// authenticator that does not count, which is accepted.
    /// </summary>
    public static bool CounterDidNotAdvance(long stored, uint reported) =>
        (stored > 0 || reported > 0) && reported <= stored;

    /// <summary>
    /// The library's checks of the assertion, or null when it does not verify. The counter is read from the
    /// result and judged by the caller, so a regression can be audited as one. <c>requireUserHandle</c> is
    /// true for a sign-in that named nobody, where the authenticator has to say whose passkey this is, and
    /// false when the options listed the user's credentials, where a handle that is present must still match.
    /// </summary>
    public static async Task<VerifyAssertionResult?> VerifyAsync(
        IFido2 fido2, AuthenticatorAssertionRawResponse assertion, string optionsJson, PasskeyCredential credential,
        bool requireUserHandle, CancellationToken ct)
    {
        var key = PasskeyJson.Decode(credential.PublicKey);
        var handle = PasskeyJson.UserHandle(credential.UserId);
        var presented = assertion.Response?.UserHandle;

        if (key is null
            || (requireUserHandle && presented is not { Length: > 0 })
            || (presented is not null && !presented.AsSpan().SequenceEqual(handle)))
        {
            return null;
        }

        try
        {
            return await fido2.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = assertion,
                OriginalOptions = AssertionOptions.FromJson(optionsJson),
                StoredPublicKey = key,
                StoredSignatureCounter = 0,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) => Task.FromResult(
                    args.UserHandle.AsSpan().SequenceEqual(handle)
                    && PasskeyJson.Encode(args.CredentialId) == credential.CredentialId),
            }, ct);
        }
        catch (Exception ex) when (PasskeyJson.IsBadInput(ex))
        {
            return null;
        }
    }
}
