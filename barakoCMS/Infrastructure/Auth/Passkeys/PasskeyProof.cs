using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>What a passkey change still needs from the caller, and the status that says so.</summary>
internal sealed record PasskeyProofResult(bool Proven, string Message, bool NeedsStepUp)
{
    public static readonly PasskeyProofResult Ok = new(true, string.Empty, false);
}

/// <summary>
/// A recent proof that the person at the keyboard is the account's owner, asked for before a passkey is
/// added or removed. A passkey is a first factor that outlives a password change and a revoked refresh
/// token, so a stolen access token alone must not be enough to plant one, or to take the owner's away.
/// </summary>
/// <remarks>
/// <para>
/// The proof is the strongest the account has: a step-up token (<c>X-Step-Up</c>) for an account with
/// MFA enrolled, else the current password, else, for an account with no password, a sign-in that began
/// no longer ago than a step-up token lasts (<c>Auth:StepUp:Seconds</c>, five minutes by default).
/// </para>
/// <para>
/// A locked account proves nothing until the lock passes, whatever it sends. A wrong password counts
/// toward the same lock as a wrong password at sign-in, through <see cref="AccountLockout"/>, so this is
/// not a way to guess the password with a stolen token. A request with no password at all is not a
/// guess and does not count. A right password clears the count, as it does at sign-in.
/// </para>
/// <para>
/// A session counts as a recent sign-in only when every row of it records how and when it began. A
/// refresh carries the start over, and gives a row that never had one the time of that refresh, so a
/// session whose start was never recorded is not taken as having just begun.
/// </para>
/// </remarks>
internal sealed class PasskeyProof(
    IDocumentSession session, IQuerySession query, IConfiguration config, IMfaService mfa, AccountLockout lockout)
{
    public const string StepUpMessage = "Enter your authenticator code to continue.";
    public const string PasswordMessage = "Current password is incorrect.";
    public const string RecentSignInMessage = "Sign in again to change your passkeys.";

    /// <summary>
    /// Checks the proof, and on a refusal writes <paramref name="refusedAction"/> to the audit log with
    /// the reason. A wrong password is also counted toward the account's lock.
    /// </summary>
    public async Task<PasskeyProofResult> CheckAsync(
        HttpContext http, User user, string? currentPassword, string tenantSlug, string refusedAction, CancellationToken ct)
    {
        var refusal = new Refusal(tenantSlug, refusedAction, DeviceContext.From(http).IpAddress);
        if (AccountLockout.LockedMessage(user) is { } locked)
        {
            return await RefuseAsync(refusal, user, "locked", new PasskeyProofResult(false, locked, false), ct);
        }

        if (await mfa.IsEnabledAsync(user.Id, ct))
        {
            return StepUpToken.ValidatedUserId(config, http.Request.Headers[StepUp.Header].ToString()) == user.Id
                ? PasskeyProofResult.Ok
                : await RefuseAsync(refusal, user, "proof_missing", new PasskeyProofResult(false, StepUpMessage, true), ct);
        }

        if (!string.IsNullOrEmpty(user.PasswordHash))
        {
            return await PasswordAsync(refusal, user, currentPassword, ct);
        }

        return await RecentSignInAsync(http, user, ct)
            ? PasskeyProofResult.Ok
            : await RefuseAsync(refusal, user, "proof_missing", new PasskeyProofResult(false, RecentSignInMessage, false), ct);
    }

    private sealed record Refusal(string TenantSlug, string Action, string? IpAddress);

    private async Task<PasskeyProofResult> PasswordAsync(Refusal refusal, User user, string? currentPassword, CancellationToken ct)
    {
        var wrong = new PasskeyProofResult(false, PasswordMessage, false);
        if (string.IsNullOrEmpty(currentPassword))
        {
            return await RefuseAsync(refusal, user, "proof_missing", wrong, ct);
        }

        if (PasswordHashing.Verify(currentPassword, user.PasswordHash))
        {
            AccountLockout.ClearFailures(session, user);
            return PasskeyProofResult.Ok;
        }

        await lockout.RecordWrongCodeAsync(session, query, refusal.TenantSlug, user, "passkey", refusal.Action,
            refusal.IpAddress, ct, reason: "wrong_password");
        return wrong;
    }

    private async Task<bool> RecentSignInAsync(HttpContext http, User user, CancellationToken ct)
    {
        if (SessionRoutes.CurrentOf(http.User) is not { } sessionId)
        {
            return false;
        }

        var cutoff = DateTime.UtcNow - StepUpToken.Lifetime(config);
        var rows = query.Query<RefreshToken>().Where(t => t.UserId == user.Id && t.SessionId == sessionId);
        var recent = await rows.AnyAsync(
            t => !t.IsRevoked && t.SignInMethod != null && t.SessionStartedAt != null && t.SessionStartedAt >= cutoff, ct);
        if (!recent)
        {
            return false;
        }

        return !await rows.AnyAsync(t => t.SignInMethod == null || t.SessionStartedAt == null, ct);
    }

    private async Task<PasskeyProofResult> RefuseAsync(
        Refusal refusal, User user, string reason, PasskeyProofResult result, CancellationToken ct)
    {
        await AuditLog.RecordAsync(session, refusal.TenantSlug, refusal.Action, user.Id, user.Username,
            metadata: new() { ["reason"] = reason }, ipAddress: refusal.IpAddress, ct: ct);
        await session.SaveChangesAsync(ct);
        return result;
    }
}
