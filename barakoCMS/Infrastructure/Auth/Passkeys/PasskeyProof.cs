using System.Security.Claims;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>What a registration still needs from the caller, and the status that says so.</summary>
internal sealed record PasskeyProofResult(bool Proven, string Message, bool NeedsStepUp)
{
    public static readonly PasskeyProofResult Ok = new(true, string.Empty, false);
}

/// <summary>
/// A recent proof that the person at the keyboard is the account's owner, asked for before a passkey is
/// added. A passkey is a first factor that outlives a password change and a revoked refresh token, so a
/// stolen access token alone must not be enough to plant one. Registration is at least as strict as
/// turning on MFA, which signs the other sessions out and tells the owner, and this goes further by
/// asking for the proof first.
/// </summary>
/// <remarks>
/// The proof is the strongest the account has: a step-up token (<c>X-Step-Up</c>) for an account with
/// MFA enrolled, else the current password, else, for an account with no password, a sign-in that began
/// no longer ago than a step-up token lasts (<c>Auth:StepUp:Seconds</c>, five minutes by default). The
/// start call asks for it. The challenge it issues is what the finish call needs, so a finish with no
/// proven start has nothing to spend.
/// </remarks>
internal static class PasskeyProof
{
    public const string StepUpMessage = "Enter your authenticator code to continue.";
    public const string PasswordMessage = "Current password is incorrect.";
    public const string RecentSignInMessage = "Sign in again to add a passkey.";

    public static async Task<PasskeyProofResult> CheckAsync(
        IQuerySession session, IConfiguration config, IMfaService mfa, ClaimsPrincipal principal,
        string? stepUpHeader, User user, string? currentPassword, CancellationToken ct)
    {
        if (await mfa.IsEnabledAsync(user.Id, ct))
        {
            return StepUpToken.ValidatedUserId(config, stepUpHeader) == user.Id
                ? PasskeyProofResult.Ok
                : new PasskeyProofResult(false, StepUpMessage, true);
        }

        if (!string.IsNullOrEmpty(user.PasswordHash))
        {
            return !string.IsNullOrEmpty(currentPassword) && PasswordHashing.Verify(currentPassword, user.PasswordHash)
                ? PasskeyProofResult.Ok
                : new PasskeyProofResult(false, PasswordMessage, false);
        }

        // No password to ask for. The session's start is carried over every refresh, so it is when the
        // person last signed in, and not when this access token was minted.
        if (Guid.TryParse(principal.FindFirst(SessionRevocation.ClaimType)?.Value, out var sessionId))
        {
            var cutoff = DateTime.UtcNow - StepUpToken.Lifetime(config);
            var recent = await session.Query<RefreshToken>()
                .AnyAsync(t => t.UserId == user.Id && t.SessionId == sessionId && t.SessionStartedAt >= cutoff, ct);
            if (recent)
            {
                return PasskeyProofResult.Ok;
            }
        }

        return new PasskeyProofResult(false, RecentSignInMessage, false);
    }
}
