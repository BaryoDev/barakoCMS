using FluentValidation;

namespace barakoCMS.Features.Auth.Login;

internal class Request
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

internal class RequestValidator : FastEndpoints.Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(x => x.Username).NotEmpty();
        RuleFor(x => x.Password).NotEmpty();
    }
}

internal class Response
{
    public string Token { get; set; } = string.Empty;
    public DateTime Expiry { get; set; }
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime RefreshTokenExpiry { get; set; }

    /// <summary>
    /// True when the password was correct but the device is not approved: no tokens are issued and an
    /// approval OTP has been emailed. The client should collect the code and call /api/auth/otp/verify.
    /// </summary>
    public bool RequiresDeviceApproval { get; set; }

    /// <summary>Human-readable note, e.g. the device-approval prompt.</summary>
    public string? Message { get; set; }

    /// <summary>
    /// On device approval, the account's email — where the OTP was sent — so the client can complete
    /// /api/auth/otp/verify. Only returned after the correct password was supplied.
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// On device approval, a random value that goes with the emailed code. Send it back as
    /// <c>approvalChallenge</c> to /api/auth/otp/verify. A tenant that does not allow sign-in codes
    /// spends the approval code only with it, so the mailbox alone is not enough. Returned only
    /// after the correct password was supplied, and never stored: the server keeps its hash.
    /// </summary>
    public string? ApprovalChallenge { get; set; }

    /// <summary>
    /// True when the password was correct but the account has MFA enabled: no tokens are issued. The
    /// client collects a TOTP/recovery code and calls /api/auth/mfa/verify with <see cref="MfaChallengeToken"/>.
    /// </summary>
    public bool RequiresMfa { get; set; }

    /// <summary>Short-lived token that authorizes completing the MFA step for this account.</summary>
    public string? MfaChallengeToken { get; set; }

    /// <summary>
    /// The second factors that can answer <see cref="MfaChallengeToken"/>: <c>totp</c> (a code from the authenticator
    /// app, or a recovery code, at /api/auth/mfa/verify) and, when the tenant allows passkeys and the user has one
    /// here, <c>passkey</c> (at /api/auth/mfa/passkey/start and /finish). Set with <see cref="RequiresMfa"/>.
    /// </summary>
    public string[]? MfaMethods { get; set; }

    /// <summary>
    /// The account holds a role that requires MFA and has not set it up. The token works only for
    /// <c>/api/auth/mfa/setup</c>, <c>/enable</c>, <c>/status</c>, refresh and logout until it does.
    /// </summary>
    public bool MfaEnrollmentRequired { get; set; }
}
