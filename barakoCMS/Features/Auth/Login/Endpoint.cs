using FastEndpoints;
using FastEndpoints.Security;
using Marten;
using Marten.Patching;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Models;
using System.Security.Cryptography;
using System.IdentityModel.Tokens.Jwt;

namespace barakoCMS.Features.Auth.Login;

[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint : Endpoint<Request, Response>
{
    private readonly barakoCMS.Repository.IUserRepository _repo;
    private readonly IQuerySession _session;
    private readonly IDocumentSession _documentSession;
    private readonly IConfiguration _config;
    private readonly barakoCMS.Infrastructure.Auth.IJwtMinter _minter;
    private readonly ILogger<Endpoint> _logger;
    private readonly barakoCMS.Core.Interfaces.IDeviceGate _deviceGate;
    private readonly barakoCMS.Core.Interfaces.IOtpService _otp;

    private readonly barakoCMS.Infrastructure.Auth.ITokenIssuer _tokenIssuer;
    private readonly barakoCMS.Infrastructure.Auth.AccountLockout _lockout;
    private readonly IDocumentStore _store;

    public Endpoint(
        barakoCMS.Repository.IUserRepository repo,
        IQuerySession session,
        IDocumentSession documentSession,
        IDocumentStore store,
        IConfiguration config,
        ILogger<Endpoint> logger,
        barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
        barakoCMS.Core.Interfaces.IOtpService otp,
        barakoCMS.Infrastructure.Multitenancy.TenantContext tenant,
        barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
        barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa,
        barakoCMS.Infrastructure.Auth.Mfa.MfaFactors factors,
        barakoCMS.Infrastructure.Auth.AccountLockout lockout,
        barakoCMS.Infrastructure.Auth.IJwtMinter minter)
    {
        _minter = minter;
        _lockout = lockout;
        _repo = repo;
        _session = session;
        _documentSession = documentSession;
        _store = store;
        _config = config;
        _logger = logger;
        _deviceGate = deviceGate;
        _otp = otp;
        _tenant = tenant;
        _tokenIssuer = tokenIssuer;
        _mfa = mfa;
        _factors = factors;
    }

    private readonly barakoCMS.Infrastructure.Auth.Mfa.MfaFactors _factors;

    private readonly barakoCMS.Infrastructure.Auth.Mfa.IMfaService _mfa;

    private readonly barakoCMS.Infrastructure.Multitenancy.TenantContext _tenant;

    public override void Configure()
    {
        Post("/api/auth/login");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting("auth")); // RateLimiting:Auth, per client IP or per renderer visitor
    }

    // Dummy password hash for timing attack prevention. Made at the current work factor, so the miss
    // path keeps costing what a real verify costs when the factor is raised.
    private static readonly string DummyPasswordHash = barakoCMS.Infrastructure.Auth.PasswordHashing.Hash("dummy_password_for_timing_attack_prevention");

    /// <summary>
    /// True when the password matches. An account with no password set never matches, and costs the
    /// same time as one that does.
    /// </summary>
    private static bool PasswordMatches(string password, string? hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            BCrypt.Net.BCrypt.Verify(password, DummyPasswordHash);
            return false;
        }

        return BCrypt.Net.BCrypt.Verify(password, hash);
    }

    /// <summary>
    /// Rewrites a hash made below the current work factor, while the verified plaintext is in hand.
    /// </summary>
    /// <remarks>
    /// In its own session, so a failed write leaves nothing queued on the one the rest of this
    /// sign-in commits through. The write is conditional on the hash it replaces: a password changed in
    /// between is the newer fact and must not be overwritten with this one.
    ///
    /// A failure is logged and the sign-in goes on. The password was correct, and the next sign-in tries
    /// again. The extra hash is paid once per account after the factor rises, not on every sign-in.
    /// </remarks>
    private async Task UpgradePasswordHashAsync(User user, string password, CancellationToken ct)
    {
        try
        {
            if (!barakoCMS.Infrastructure.Auth.PasswordHashing.NeedsRehash(user.PasswordHash))
            {
                return;
            }

            var upgraded = barakoCMS.Infrastructure.Auth.PasswordHashing.Hash(password);

            await using var session = _store.LightweightSession();
            session.QueueSqlCommand(
                $"update {_store.Options.DatabaseSchemaName}.mt_doc_users "
              + "set data = jsonb_set(data, '{PasswordHash}', to_jsonb(?::text)) "
              + "where id = ? and data ->> 'PasswordHash' = ?",
                upgraded, user.Id, user.PasswordHash);
            await session.SaveChangesAsync(ct);

            user.PasswordHash = upgraded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not upgrade the password hash for user {UserId}; the next sign-in will try again", user.Id);
        }
    }

    /// <summary>
    /// A password that checks out for an account with MFA enrolled: no tokens, a challenge token naming this
    /// tenant, and the second factors that can answer it.
    /// </summary>
    private async Task ChallengeAsync(User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
    {
        var (challenge, _) = barakoCMS.Infrastructure.Auth.Mfa.MfaChallengeToken.Create(_minter, _config, user.Id, null, "password", _tenant.Slug);
        await AuditLog.RecordAsync(_documentSession, _tenant.Slug, "auth.mfa.challenge", user.Id, user.Username,
            ipAddress: device.IpAddress, ct: ct);
        await _documentSession.SaveChangesAsync(ct);
        _logger.LogInformation("Password OK for {Username}; MFA required", user.Username);
        await Send.ResponseAsync(new Response
        {
            RequiresMfa = true,
            MfaChallengeToken = challenge,
            MfaMethods = await _factors.OfferedAsync(user.Id, "password", ct),
            Message = "Enter the code from your authenticator app.",
        });
    }

    /// <summary>
    /// Answers a locked or blocked account like a wrong password, with the same verify. A block is
    /// audited with its own reason so an administrator can tell it from a lock.
    /// </summary>
    private async Task RefuseLockedOrBlockedAsync(
        barakoCMS.Models.User user, Request req, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
    {
        BCrypt.Net.BCrypt.Verify(req.Password, DummyPasswordHash);

        var blocked = barakoCMS.Infrastructure.Auth.AccountBlock.Is(user);
        _logger.LogWarning("Login attempt for {State} account: {Username}", blocked ? "blocked" : "locked", req.Username);

        var metadata = blocked
            ? new Dictionary<string, object> { ["reason"] = barakoCMS.Infrastructure.Auth.AccountBlock.LoginAuditReason }
            : new Dictionary<string, object> { ["reason"] = "locked_out", ["lockoutUntil"] = user.LockoutUntil!.Value };
        await AuditLog.RecordAsync(_documentSession, _tenant.Slug, barakoCMS.Infrastructure.Auth.AccountBlock.LoginAuditAction,
            user.Id, user.Username, metadata: metadata, ipAddress: device.IpAddress, ct: ct);
        await _documentSession.SaveChangesAsync(ct);
        ThrowError("Invalid credentials", 401);
    }

    /// <summary>
    /// Refuses a tenant that does not allow passwords, before the account is looked at, so the
    /// answer is the same for every username and says only what the tenant allows.
    /// </summary>
    public override async Task OnBeforeHandleAsync(Request req, CancellationToken ct)
    {
        var method = barakoCMS.Models.TenantSignInPolicy.Password;
        if (!await barakoCMS.Infrastructure.Auth.TenantSignIn.AllowsAsync(_session, _tenant.Slug, method, ct))
        {
            ThrowError(barakoCMS.Infrastructure.Auth.TenantSignIn.RefusedMessage(method), 403);
        }
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var device = barakoCMS.Infrastructure.DeviceContext.From(HttpContext);
        var user = await _repo.GetByUsernameAsync(req.Username, ct);

        if (user == null)
        {
            // Prevent timing attack: always perform BCrypt verification even for non-existent users
            // This ensures consistent response time regardless of whether user exists
            BCrypt.Net.BCrypt.Verify(req.Password, DummyPasswordHash);

            _logger.LogWarning("Login attempt for non-existent user: {Username}", req.Username);
            await AuditLog.RecordAsync(_documentSession, _tenant.Slug, "auth.login.failed", null, req.Username,
                metadata: new() { ["reason"] = "unknown_user" }, ipAddress: device.IpAddress, ct: ct);
            await _documentSession.SaveChangesAsync(ct);
            ThrowError("Invalid credentials", 401);
            return;
        }

        // A locked account answers exactly as a wrong password and an unknown username do, and burns
        // the same verify. An account that does not exist never locks, so any distinct answer here
        // tells a caller the username is real, and a stated duration tells them when to lock it
        // again. The owner hears about the lock by email instead, when it is set (#640).
        if (barakoCMS.Infrastructure.Auth.AccountBlock.Is(user)
            || (user.LockoutUntil.HasValue && user.LockoutUntil.Value > DateTime.UtcNow))
        {
            await RefuseLockedOrBlockedAsync(user, req, device, ct);
            return;
        }

        // Verify password.
        //
        // An account created by social sign-in has PasswordHash = "", and BCrypt.Verify throws
        // SaltParseException on an empty hash rather than returning false. That turned a password
        // attempt against a social-created account into a 500 while every other bad-credential path
        // returns the same 401, which is a username oracle sitting on the one endpoint that took
        // care to avoid one (see the dummy-hash timing defence above). Burn the same dummy verify so
        // the timing matches too, then fail closed with the identical message.
        if (!PasswordMatches(req.Password, user.PasswordHash))
        {
            // Atomic SQL-level increment so concurrent failed attempts can't be lost to a
            // read-modify-write race (which would let an attacker bypass the lockout threshold).
            _documentSession.Patch<User>(user.Id).Increment(x => x.FailedLoginAttempts);
            await _documentSession.SaveChangesAsync(ct);

            // Re-read the authoritative count and lock out once the threshold is reached.
            var refreshed = await _session.LoadAsync<User>(user.Id, ct);
            var attempts = refreshed?.FailedLoginAttempts ?? 0;

            // Only the request that actually sets the lock records it; the owner's notice is queued
            // there too, so concurrent failures past the threshold produce one of each.
            if (attempts >= barakoCMS.Infrastructure.Auth.AccountLockout.MaxFailedAttempts
                && await _lockout.TryLockAsync(user, ct))
            {
                _logger.LogWarning(
                    "Account locked due to failed login attempts: {Username}",
                    req.Username);
                await AuditLog.RecordAsync(_documentSession, _tenant.Slug, "auth.account.locked", user.Id, user.Username,
                    metadata: new() { ["attempts"] = attempts }, ipAddress: device.IpAddress, ct: ct);
                await _documentSession.SaveChangesAsync(ct);
            }

            _logger.LogWarning(
                "Failed login attempt for user: {Username}, Attempts: {Attempts}",
                req.Username, attempts);
            await AuditLog.RecordAsync(_documentSession, _tenant.Slug, "auth.login.failed", user.Id, user.Username,
                metadata: new() { ["reason"] = "bad_password", ["attempts"] = attempts }, ipAddress: device.IpAddress, ct: ct);
            await _documentSession.SaveChangesAsync(ct);

            ThrowError("Invalid credentials", 401);
            return;
        }

        if (user.FailedLoginAttempts > 0 || user.LockoutUntil.HasValue)
        {
            barakoCMS.Infrastructure.Auth.AccountLockout.ClearFailures(_documentSession, user);
            await _documentSession.SaveChangesAsync(ct);
        }

        await UpgradePasswordHashAsync(user, req.Password, ct);

        // MFA: if the account has a second factor enrolled, the password alone is not enough. Issue a
        // short-lived challenge bound to this user instead of tokens; the client completes the sign-in at
        // /api/auth/mfa/verify. This takes precedence over device approval — MFA is the stronger factor.
        if (await _mfa.IsEnabledAsync(user.Id, ct))
        {
            await ChallengeAsync(user, device, ct);
            return;
        }

        // Device trust: if this password sign-in comes from an unknown device, don't issue tokens —
        // send an OTP so the user can approve the device (which trusts it on verify).
        var gate = await _deviceGate.EvaluatePasswordAsync(user, device, ct);
        if (gate.Decision == barakoCMS.Core.Interfaces.DeviceDecision.ApprovalRequired)
        {
            await RequestDeviceApprovalAsync(user, device, ct);
            return;
        }

        // Mint through the issuer so the tenant-access check runs. `X-Tenant` is client-supplied, so
        // valid credentials alone must not be enough to get a token scoped to an arbitrary tenant.
        var sessionId = Guid.NewGuid();
        var issued = await _tokenIssuer.IssueAccessTokenAsync(
            user, _tenant.Slug, barakoCMS.Infrastructure.Auth.SessionRevocation.With(gate.Claims, sessionId), ct);
        if (!issued.Allowed)
        {
            await RefuseTenantAsync(user, device, issued.DenialReason, ct);
            return;
        }

        var accessTokenExpiry = issued.ExpiresAt;
        var jwtToken = issued.Token;

        // The refresh token lives seven days, or the tenant's session length when that is shorter.
        var refreshTokenString = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var refreshTokenExpiry = DateTime.UtcNow.Add(issued.RefreshLifetime);
        var refreshToken = RefreshToken.StartSession(user.Id, refreshTokenString, refreshTokenExpiry, device, "password", sessionId);

        _documentSession.Store(refreshToken);
        await AuditLog.RecordAsync(_documentSession, _tenant.Slug, "auth.login.succeeded", user.Id, user.Username,
            ipAddress: device.IpAddress, ct: ct);
        await _documentSession.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Successful login for user: {Username}, UserId: {UserId}",
            user.Username, user.Id);

        // Also in a cookie page script cannot read. The body still carries it for
        // non-browser callers; see RefreshTokenCookie for why this is an addition.
        barakoCMS.Infrastructure.Auth.RefreshTokenCookie.Set(HttpContext, refreshTokenString, refreshTokenExpiry);

        await Send.ResponseAsync(new Response
        {
            Token = jwtToken,
            Expiry = accessTokenExpiry,
            RefreshToken = refreshTokenString,
            RefreshTokenExpiry = refreshTokenExpiry,
            MfaEnrollmentRequired = issued.MfaEnrollmentRequired,
        });
    }

    private async Task RequestDeviceApprovalAsync(User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
    {
        // No code is mailed to, and no device approved for, an account the tenant would refuse a
        // token. Answered as the issuer's own refusal below is.
        if (await _tokenIssuer.TokenDenialAsync(user, _tenant.Slug, ct) is { } denial)
        {
            await RefuseTenantAsync(user, device, denial, ct);
            return;
        }

        var sent = await SendApprovalCodeAsync(user, device, ct);
        if (sent is null)
        {
            // Safe to say so here: the password was already correct, so there is nothing left
            // to enumerate. Telling this caller to check their email would leave them waiting
            // for a message that was never sent, on the one path where that reads as being
            // locked out of their own instance.
            _logger.LogError("Could not send the device approval code to {Username}", user.Username);
            await Send.ResponseAsync(new Response
            {
                RequiresDeviceApproval = true,
                Message = "This device needs approval, but the code could not be emailed. Contact your administrator.",
                Email = user.Email,
            }, 503);
            return;
        }

        _logger.LogInformation("Password login from an unapproved device for {Username}; sent approval OTP", user.Username);
        await Send.ResponseAsync(new Response
        {
            RequiresDeviceApproval = true,
            Message = "This device isn't approved yet. Enter the code we emailed to approve it.",
            Email = user.Email,
            ApprovalChallenge = sent.Challenge,
        });
    }

    // Outside Development, a mock-only email service would report success and send nothing, so it
    // counts as not sent and the caller answers 503.
    private async Task<barakoCMS.Core.Interfaces.ApprovalCodeSent?> SendApprovalCodeAsync(User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct) =>
        barakoCMS.Features.Settings.Email.EmailProvider.CannotSendCodes(
            Resolve<barakoCMS.Core.Interfaces.IEmailService>(), Resolve<IHostEnvironment>())
            ? null
            : await _otp.SendApprovalCodeAsync(user, device, ct);

    // Same message as bad credentials on purpose: telling an attacker "right password,
    // wrong tenant" confirms both the account and the tenant's existence.
    private async Task RefuseTenantAsync(User user, barakoCMS.Infrastructure.DeviceContext device, string? reason, CancellationToken ct)
    {
        _logger.LogWarning(
            "Login refused for {Username}: not permitted on tenant {Tenant} ({Reason})",
            user.Username, _tenant.Slug, reason);
        await AuditLog.RecordAsync(_documentSession, _tenant.Slug, "auth.login.failed", user.Id, user.Username,
            metadata: new() { ["reason"] = "tenant_denied", ["denialReason"] = reason ?? "" }, ipAddress: device.IpAddress, ct: ct);
        await _documentSession.SaveChangesAsync(ct);
        ThrowError("Invalid credentials", 401);
    }
}
