using System.Security.Cryptography;
using FastEndpoints.Security;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace BarakoCMS.ExternalAuth;

/// <summary>
/// Shared sign-in for external identity providers (Facebook, LinkedIn, and the rest). A provider
/// proves the person's email; we match it to a global user (creating one if new) and mint the same tenant-scoped,
/// device-bound access + refresh token the email/password flows issue. One place so every provider
/// stays consistent with core's auth rules — the seam that will move into a barakoCMS module.
/// </summary>
public static class SocialSignIn
{
    /// <summary>
    /// Tokens for a successful sign-in, or <see cref="Denied"/> when the provider did not verify the
    /// email, or the person proved their email but has no claim to the club they asked for.
    /// </summary>
    public sealed record Tokens(string Token, string Refresh, bool RequiresMfa = false, string? MfaChallenge = null)
    {
        public bool Allowed => Token.Length > 0;

        public static Tokens Denied() => new(string.Empty, string.Empty);

        /// <summary>Email proven, but the account has MFA enrolled — finish at /api/auth/mfa/verify.</summary>
        public static Tokens MfaRequired(string challenge) => new(string.Empty, string.Empty, true, challenge);
    }

    /// <summary>Profile fields a provider shared (any may be null). Only non-null values are stored.</summary>
    public sealed record ProfileData(
        string? Name, string? PhotoUrl, string? Birthday, string? Location, string Source)
    {
        /// <summary>
        /// <see cref="ExternalIdentity.KeyOf"/> of the provider account, set by the sign-in so the
        /// stored profile can be found again from a provider id (a deletion request has nothing
        /// else). Never the raw provider id.
        /// </summary>
        public string? AccountKey { get; init; }
    }

    /// <summary>
    /// Sign-in through one of the OAuth providers (Google, Facebook, GitHub, LinkedIn). It names the
    /// account by the provider's own user id, so a person whose address changes at the provider
    /// still reaches the same local user. Needs <paramref name="provider"/> to be one of the
    /// <see cref="ExternalProviders"/> keys, which is also the issuer of the link.
    /// </summary>
    /// <remarks>
    /// <c>subject</c> is the provider's stable id for the person: Google and LinkedIn <c>sub</c>,
    /// Facebook <c>id</c>, GitHub numeric id. <c>emailVerified</c> is the provider's own rule, and
    /// only a first sign-in reads it, to match a local user by address. A linked account is found by
    /// subject, with or without an address. <c>claims</c> is what the provider says that the person
    /// cannot edit, for the tenant's role map. <c>emailTrustedByOperator</c> marks a verification the
    /// provider did not make: it still lets an unlinked sign-in match by address, but links nothing
    /// to the user it matched, so the match does not outlive the operator's setting.
    /// </remarks>
    public static Task<(Tokens Tokens, bool EmailNotVerified)> IssueForProviderAsync(
        IDocumentSession session,
        IConfiguration config,
        barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
        barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
        barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa,
        HttpContext http,
        string provider,
        string subject,
        string? email,
        bool emailVerified,
        string club,
        CancellationToken ct,
        ProfileData? profile = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? claims = null,
        bool emailTrustedByOperator = false)
    {
        // A linked account signs in without an address. An unlinked one needs a usable address, and
        // without one the sign-in is refused the same way an unverified address is.
        var usable = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(usable) || !usable.Contains('@'))
        {
            usable = null;
        }

        var identity = new OidcIdentity(provider, subject, usable, emailVerified, profile?.Name, profile?.PhotoUrl)
        {
            Claims = claims ?? new Dictionary<string, IReadOnlyList<string>>(),
            EmailTrustedByOperator = emailTrustedByOperator,
        };
        return IssueForIdentityAsync(
            session, config, deviceGate, tokenIssuer, mfa, http, identity, provider, club, ct, null, profile);
    }

    /// <summary>
    /// Sign-in for a provider that names the account by issuer and subject. A known pair signs its
    /// linked user in whatever the token says about email. An unknown pair is linked by email, and
    /// only when the provider vouches for the address: to the local user holding it, or to a new
    /// one. Without that the sign-in is refused and nothing is stored.
    /// </summary>
    /// <returns>
    /// The tokens, and whether the refusal was the unverified address rather than the tenant check.
    /// </returns>
    internal static async Task<(Tokens Tokens, bool EmailNotVerified)> IssueForIdentityAsync(
        IDocumentSession session,
        IConfiguration config,
        barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
        barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
        barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa,
        HttpContext http,
        OidcIdentity identity,
        string provider,
        string club,
        CancellationToken ct,
        Action<IDocumentSession>? beforeFinalCommit = null,
        ProfileData? profileOverride = null)
    {
        if (!await TenantSignIn.AllowsAsync(session, club, TenantSignInPolicy.Social, ct))
        {
            return (Tokens.Denied(), false);
        }

        var key = ExternalIdentity.KeyOf(identity.Issuer, identity.Subject);
        var link = await session.LoadAsync<ExternalIdentity>(key, ct);

        // A link whose user has been deleted is treated as no link. Otherwise removing an account
        // would lock its provider identity out for good, with nothing an administrator could undo.
        var user = link is null ? null : await session.LoadAsync<User>(link.UserId, ct);
        if (barakoCMS.Infrastructure.Auth.AccountBlock.Is(user))
        {
            await RecordBlockedAsync(session, club, user!, http, ct);
            return (Tokens.Denied(), false);
        }

        var signUp = await SignUpPolicy.DecideAsync(session, club, ct);
        var created = false;

        if (user is null)
        {
            var match = await MatchByEmailAsync(session, http, identity, key, provider, club, signUp, ct);
            if (match.User is null)
            {
                return (Tokens.Denied(), match.EmailNotVerified);
            }

            (user, created) = (match.User, match.Created);
        }

        var mapped = await MappedRolesAsync(session, config, identity, provider, club, ct);

        var profile = (profileOverride ?? new ProfileData(identity.Name, identity.Picture, null, null, provider))
            with { AccountKey = key };
        return (await IssueForUserAsync(
            session, config, deviceGate, tokenIssuer, mfa, http, user, club, created ? signUp : null, ct, profile, beforeFinalCommit, mapped, provider), false);
    }

    private static async Task RecordBlockedAsync(
        IDocumentSession session, string club, User user, HttpContext http, CancellationToken ct)
    {
        // The club comes from the caller and TenantSignIn accepts an unregistered one, so an audit
        // row is only filed under a tenant that exists. Anything else goes to the default tenant.
        var slug = TenantSlugs.Normalise(club);
        if (slug != Tenant.DefaultSlug && !await session.Query<Tenant>().AnyAsync(t => t.Slug == slug, ct))
        {
            slug = Tenant.DefaultSlug;
        }

        await barakoCMS.Infrastructure.Auth.AccountBlock.RecordRefusedLoginAsync(
            session, slug, user, barakoCMS.Infrastructure.DeviceContext.From(http).IpAddress, ct);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Links an unknown identity by its verified address, to the local user holding it or to a new
    /// one. A null user is a refusal. A blocked account is refused before any link is stored.
    /// </summary>
    private static async Task<(User? User, bool Created, bool EmailNotVerified)> MatchByEmailAsync(
        IDocumentSession session, HttpContext http, OidcIdentity identity, string key, string provider, string club,
        SignUpDecision signUp, CancellationToken ct)
    {
        var email = identity.Email;
        if (email is null || !identity.EmailVerified)
        {
            return (null, false, true);
        }

        var user = await session.Query<User>().FirstOrDefaultAsync(u => u.NormalizedEmail == email, ct);
        if (barakoCMS.Infrastructure.Auth.AccountBlock.Is(user))
        {
            await RecordBlockedAsync(session, club, user!, http, ct);
            return (null, false, false);
        }

        var created = false;
        if (user is null)
        {
            if (signUp.Outcome == SignUpOutcome.Refused)
            {
                return (null, false, false);
            }

            user = await NewUserAsync(session, email, ct);
            created = true;
        }

        // An address the operator chose to trust, and the provider did not vouch for, may sign
        // in to the account holding it, but is not made permanent. A new account is its own.
        if (created || !identity.EmailTrustedByOperator)
        {
            session.Store(new ExternalIdentity
            {
                Id = key, Issuer = identity.Issuer, Subject = identity.Subject,
                UserId = user.Id, Provider = provider, LinkedAt = DateTime.UtcNow,
            });
        }

        return (user, created, false);
    }

    /// <summary>A new local user for a verified address, stored on the session.</summary>
    private static async Task<User> NewUserAsync(IDocumentSession session, string email, CancellationToken ct)
    {
        // NormalizedUsername is unique, and somebody may already use this address as a name.
        var username = await session.Query<User>().AnyAsync(u => u.NormalizedUsername == email, ct)
            ? $"{email}+{Guid.NewGuid():N}"[..(email.Length + 9)]
            : email;
        var user = new User { Id = Guid.NewGuid(), Email = email, Username = username, PasswordHash = "" };
        session.Store(user);
        return user;
    }

    /// <summary>
    /// Trusts the device the sign-in came from, unless the tenant would refuse the account a token,
    /// in which case the claims are null and nothing is trusted. A mapped grant makes the person a
    /// member inside the sign-in transaction, so a sign-in with one is not asked beforehand.
    /// </summary>
    private static async Task<(DeviceContext Device, IReadOnlyList<System.Security.Claims.Claim>? Claims)> TrustDeviceAsync(
        HttpContext http,
        IDocumentSession session,
        barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
        barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
        User user,
        string tenantSlug,
        MappedRoles? mapped,
        Action<IDocumentSession>? beforeFinalCommit,
        CancellationToken ct)
    {
        var device = DeviceContext.From(http);
        if (mapped is null && await tokenIssuer.TokenDenialAsync(user, tenantSlug, ct) is not null)
        {
            // The same persisting the refused sign-in below does, so the profile merge is kept.
            beforeFinalCommit?.Invoke(session);
            await session.SaveChangesAsync(ct);
            return (device, null);
        }

        return (device, await deviceGate.TrustOnOtpAsync(user, device, ct));
    }

    /// <summary>
    /// Everything after the provider has said who this is: the profile merge, the second factor, the
    /// device, and the token from core's issuer, which is where tenant membership is decided.
    /// </summary>
    /// <param name="session">The request's session, which this commits.</param>
    /// <param name="config">Where the MFA challenge is signed from.</param>
    /// <param name="deviceGate">Trusts the device the sign-in came from.</param>
    /// <param name="tokenIssuer">Core's issuer, which decides tenant membership.</param>
    /// <param name="mfa">Whether the account has a second factor.</param>
    /// <param name="http">The request, for the device.</param>
    /// <param name="user">Who the provider proved this is.</param>
    /// <param name="club">The tenant asked for.</param>
    /// <param name="signUp">
    /// The tenant's sign-up decision when this request created the account, which an Open tenant
    /// acts on here. Null for an existing account: that is a sign-in, the same as registering with an
    /// address that already has an account, and the issuer's membership check decides it.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="profile">What the provider shared, merged into the stored profile.</param>
    /// <param name="beforeFinalCommit">
    /// Queues writes that must commit with the outcome and with nothing earlier. Trusting a device
    /// commits the session on its own, so work queued before that would commit before the token is
    /// issued.
    /// </param>
    private static async Task<Tokens> IssueForUserAsync(
        IDocumentSession session,
        IConfiguration config,
        barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
        barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
        barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa,
        HttpContext http,
        User user,
        string club,
        SignUpDecision? signUp,
        CancellationToken ct,
        ProfileData? profile,
        Action<IDocumentSession>? beforeFinalCommit,
        MappedRoles? mapped,
        string provider)
    {
        // Open sign-up makes this person a member before the issuer looks for one. Committed now,
        // with the account it may have just created, because the issuer reads memberships from
        // the database and nothing queued by beforeFinalCommit is in the session yet.
        if (signUp is not null && await SignUpPolicy.StageJoinAsync(session, signUp, user, ct))
        {
            await session.SaveChangesAsync(ct);
        }

        if (profile is not null)
        {
            await StageProfileAsync(session, user, profile, ct);
        }

        var tenantSlug = string.IsNullOrEmpty(club) ? Tenant.DefaultSlug : club;

        // A provider proving email ownership is a first factor. If the account enrolled MFA, do not mint
        // tokens here — return a challenge so the flow completes at /api/auth/mfa/verify. Otherwise a
        // provider account takeover would sidestep the second factor.
        if (await mfa.IsEnabledAsync(user.Id, ct))
        {
            if (signUp is null && !await FacebookDeletionFlow.HoldPendingForSignInAsync(session, user.Id, ct))
            {
                return Tokens.Denied();
            }

            FacebookDeletionFlow.StageKeepOnSignIn(session, user.Id);
            beforeFinalCommit?.Invoke(session);
            await session.SaveChangesAsync(ct); // persist the user/profile created above
            var challenge = await MfaChallengeAsync(session, mfa, user, tenantSlug, mapped, SignInMethodFor(provider), ct);
            return Tokens.MfaRequired(challenge);
        }

        // The profile and link are queued and the device gate may commit them, so an account erased
        // since it was loaded is refused before that. A new account has no request to race.
        if (signUp is null && !await FacebookDeletionFlow.HoldPendingForSignInAsync(session, user.Id, ct))
        {
            return Tokens.Denied();
        }

        var (device, deviceClaims) = await TrustDeviceAsync(http, session, deviceGate, tokenIssuer, user, tenantSlug, mapped, beforeFinalCommit, ct);
        if (deviceClaims is null) return Tokens.Denied();
        if (mapped is not null)
        {
            return await IssueWithGrantAsync(
                session, http, user, tenantSlug, mapped, deviceClaims, device, SignInMethodFor(provider), beforeFinalCommit, ct);
        }

        // A provider proving the person owns an email address says who they are, not which clubs
        // they belong to — `club` arrives from the caller exactly like the X-Tenant header does.
        // Mint through core's issuer so this module is held to the same membership check as the
        // password and OTP flows rather than re-deciding it here.
        var sessionId = Guid.NewGuid();
        var issued = await tokenIssuer.IssueAccessTokenAsync(user, tenantSlug, barakoCMS.Infrastructure.Auth.SessionRevocation.With(deviceClaims, sessionId), ct);
        if (!issued.Allowed)
        {
            // The user record and any profile merge above are still worth persisting; they are not
            // sensitive and re-doing the provider round trip on a retry would be wasteful.
            beforeFinalCommit?.Invoke(session);
            await session.SaveChangesAsync(ct);
            return Tokens.Denied();
        }

        // Again in the transaction that commits the token: the gate above may have committed and
        // released the first hold, and the person may have been erased since.
        if (signUp is null && !await FacebookDeletionFlow.HoldPendingForSignInAsync(session, user.Id, ct))
        {
            return Tokens.Denied();
        }

        var refresh = StageRefreshToken(session, user, issued.RefreshLifetime, device, SignInMethodFor(provider), sessionId);
        FacebookDeletionFlow.StageKeepOnSignIn(session, user.Id);
        beforeFinalCommit?.Invoke(session);
        await session.SaveChangesAsync(ct);

        return new Tokens(issued.Token, refresh);
    }

    /// <summary>
    /// The challenge for a person who owes a second factor. It carries the roles the map earned,
    /// minus any a claim may not grant, for core's verify step to grant once the factor passes.
    /// </summary>
    private static async Task<string> MfaChallengeAsync(
        IDocumentSession session, barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa, User user, string tenantSlug,
        MappedRoles? mapped, string method, CancellationToken ct)
    {
        List<Guid>? roles = null;
        if (mapped is not null && tenantSlug != Tenant.DefaultSlug)
        {
            var refused = await barakoCMS.Infrastructure.Auth.ExternalRoleGrant.RefusedAsync(session, tenantSlug, mapped.RoleIds, ct);
            roles = mapped.RoleIds.Except(refused).ToList();
        }

        return mfa.CreateChallengeToken(user.Id, method, tenantSlug, mapped?.Provider, roles);
    }

    /// <summary>
    /// <c>social:&lt;provider&gt;</c>, with the <c>oauth:</c> prefix core's constants carry dropped so
    /// the value reads <c>social:google</c>.
    /// </summary>
    private static string SignInMethodFor(string provider)
    {
        var name = provider.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase) ? provider[6..] : provider;
        return $"social:{name}";
    }

    private static string StageRefreshToken(
        IDocumentSession session, User user, TimeSpan lifetime, DeviceContext device, string method, Guid sessionId)
    {
        var refresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        session.Store(RefreshToken.StartSession(
            user.Id, refresh, DateTime.UtcNow.Add(lifetime), device, method, sessionId));
        return refresh;
    }

    /// <summary>
    /// Grants the mapped roles, issues the token and stores the refresh token in one transaction,
    /// so a sign-in the issuer refuses grants nothing. The issuer reads memberships through that
    /// transaction, so it sees the grant before it commits. Runs after the second factor: a person
    /// with one enrolled is returned a challenge before this, and core's verify step grants what the
    /// challenge carries.
    /// </summary>
    /// <remarks>
    /// The account, link and profile commit first, as they do when the issuer refuses.
    /// <paramref name="beforeFinalCommit"/> joins the transaction, so the nonce is spent with the
    /// grant and the token, or with the refusal.
    /// </remarks>
    private static async Task<Tokens> IssueWithGrantAsync(
        IDocumentSession session, HttpContext http, User user, string tenantSlug, MappedRoles mapped,
        IReadOnlyList<Claim> deviceClaims, DeviceContext device, string method,
        Action<IDocumentSession>? beforeFinalCommit, CancellationToken ct)
    {
        await session.SaveChangesAsync(ct);

        var sessionId = Guid.NewGuid();
        var granted = false;
        var transaction = http.RequestServices.GetRequiredService<barakoCMS.Infrastructure.Services.IContentBatchRunner>();
        var tokens = await transaction.RunAsync<Tokens?>(async (scope, token) =>
        {
            var writes = scope.GetRequiredService<IDocumentSession>();
            if (!await FacebookDeletionFlow.HoldPendingForSignInAsync(writes, user.Id, token))
            {
                return new barakoCMS.Infrastructure.Services.ContentBatchOutcome<Tokens?>(null, Commit: false);
            }

            granted = await StageMappedRolesAsync(writes, user, tenantSlug, mapped, token);
            await writes.SaveChangesAsync(token);

            var issued = await scope.GetRequiredService<ITokenIssuer>()
                .IssueAccessTokenAsync(
                    user, tenantSlug, barakoCMS.Infrastructure.Auth.SessionRevocation.With(deviceClaims, sessionId), token);
            if (!issued.Allowed)
            {
                return new barakoCMS.Infrastructure.Services.ContentBatchOutcome<Tokens?>(null, Commit: false);
            }

            var refresh = StageRefreshToken(writes, user, issued.RefreshLifetime, device, method, sessionId);
            FacebookDeletionFlow.StageKeepOnSignIn(writes, user.Id);
            beforeFinalCommit?.Invoke(writes);
            return new barakoCMS.Infrastructure.Services.ContentBatchOutcome<Tokens?>(
                new Tokens(issued.Token, refresh), Commit: true);
        }, ct);

        if (tokens is null)
        {
            beforeFinalCommit?.Invoke(session);
            await session.SaveChangesAsync(ct);
            return Tokens.Denied();
        }

        if (granted)
        {
            http.RequestServices.GetService<barakoCMS.Infrastructure.Services.IPermissionResolver>()
                ?.InvalidateUserPermissions(user.Id);
        }

        return tokens;
    }

    /// <summary>The roles the tenant's map gives for a sign-in's claims, and the provider they came from.</summary>
    internal sealed record MappedRoles(List<Guid> RoleIds, string Provider);

    /// <summary>
    /// Reads the tenant's map and what it gives this sign-in. Nothing is written, so a person who
    /// still owes a second factor has been given nothing yet. The map runs on every sign-in, so a
    /// person added to a group at the provider has the role the next time they sign in.
    /// </summary>
    private static async Task<MappedRoles?> MappedRolesAsync(
        IDocumentSession session, IConfiguration config, OidcIdentity identity, string provider, string club, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(club) || identity.Claims.Count == 0)
        {
            return null;
        }

        var map = await session.LoadAsync<ExternalRoleMap>(club.Trim().ToLowerInvariant(), ct);
        if (map is null)
        {
            return null;
        }

        var roles = RoleMaps.RolesFor(map, identity.Claims, provider, identity.Issuer, RoleMaps.IssuerRequired(config, provider));
        return roles.Count == 0 ? null : new MappedRoles(roles, provider);
    }

    private static Task<bool> StageMappedRolesAsync(
        IDocumentSession session, User user, string tenantSlug, MappedRoles mapped, CancellationToken ct) =>
        ExternalRoleGrant.StageAsync(session, user, tenantSlug, mapped.RoleIds, mapped.Provider, ct);

    /// <summary>Merges what the provider shared into the stored profile, keeping a field it left out.</summary>
    private static async Task StageProfileAsync(IDocumentSession session, User user, ProfileData profile, CancellationToken ct)
    {
        var sp = await session.Query<SocialProfile>().FirstOrDefaultAsync(p => p.UserId == user.Id, ct)
                 ?? new SocialProfile { Id = Guid.NewGuid(), UserId = user.Id };
        // Which fields Facebook last supplied, so a deletion request clears those and nothing a
        // later provider wrote. Read before the merge, because a row from before this tracking
        // is worked out from what it holds.
        var facebook = SocialProfileFields.FacebookFieldsOf(sp);
        var fromFacebook = profile.Source == FacebookDeletionFlow.FacebookProfileSource;
        void Merge(string field, string? value, Action<string> set)
        {
            if (value is null)
            {
                return;
            }

            set(value);
            if (fromFacebook)
            {
                facebook.Add(field);
            }
            else
            {
                facebook.Remove(field);
            }
        }

        Merge(nameof(SocialProfile.Name), profile.Name, v => sp.Name = v);
        Merge(nameof(SocialProfile.PhotoUrl), profile.PhotoUrl, v => sp.PhotoUrl = v);
        Merge(nameof(SocialProfile.Birthday), profile.Birthday, v => sp.Birthday = v);
        Merge(nameof(SocialProfile.Location), profile.Location, v => sp.Location = v);
        sp.FacebookFields = facebook.Order().ToList();
        if (fromFacebook && profile.AccountKey is not null)
        {
            sp.FacebookKey = profile.AccountKey;
        }

        sp.Source = profile.Source;
        sp.UpdatedAt = DateTime.UtcNow;
        session.Store(sp);
    }

    /// <summary>The SPA callback URL the provider callbacks redirect to, with tokens in the fragment.</summary>
    public static string FrontendCallback(string baseUrl, string token, string refresh, string club) =>
        $"{baseUrl}/auth/social#token={Uri.EscapeDataString(token)}" +
        $"&refresh={Uri.EscapeDataString(refresh)}&club={Uri.EscapeDataString(club)}";

    /// <summary>Callback when the account needs MFA: carries the challenge for the SPA to complete /mfa/verify.</summary>
    public static string FrontendMfaCallback(string baseUrl, string challenge, string club) =>
        $"{baseUrl}/auth/social#mfa_challenge={Uri.EscapeDataString(challenge)}&club={Uri.EscapeDataString(club)}";

    /// <summary>The login page with an error for the person, back in the club they started from.</summary>
    public static string FrontendError(string baseUrl, string message, string club) =>
        $"{baseUrl}/login?fberror={Uri.EscapeDataString(message)}"
        + (string.IsNullOrEmpty(club) ? "" : $"&club={Uri.EscapeDataString(club)}");

    /// <summary>
    /// The end of every OAuth callback once the provider has answered: sign in through the identity
    /// link and pick where the browser goes next. <paramref name="label"/> names the provider to the
    /// person, and <paramref name="noEmailMessage"/> is the refusal for an unlinked sign-in with no
    /// usable address.
    /// </summary>
    internal static async Task<string> CallbackRedirectAsync(
        IDocumentSession session,
        IConfiguration config,
        barakoCMS.Core.Interfaces.IDeviceGate deviceGate,
        barakoCMS.Infrastructure.Auth.ITokenIssuer tokenIssuer,
        barakoCMS.Infrastructure.Auth.Mfa.IMfaService mfa,
        HttpContext http,
        string provider,
        string label,
        string noEmailMessage,
        string? subject,
        string email,
        bool emailVerified,
        string club,
        string baseUrl,
        CancellationToken ct,
        ProfileData profile,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? claims,
        bool emailTrustedByOperator = false)
    {
        if (string.IsNullOrEmpty(subject))
        {
            return FrontendError(baseUrl, $"Couldn't reach {label}. Please try again, or use your email code.", club);
        }

        // Before anything is issued: a refresh token is saved by the sign-in, and a handoff that
        // cannot store its code would leave that token behind.
        if (SocialHandoff.Enabled(config) && await SocialHandoff.RefusalAsync(session, http, baseUrl, club, ct) is { } refusal)
        {
            return refusal;
        }

        Tokens tokens;
        bool emailNotVerified;
        try
        {
            (tokens, emailNotVerified) = await IssueForProviderAsync(
                session, config, deviceGate, tokenIssuer, mfa, http, provider, subject, email, emailVerified, club, ct, profile, claims, emailTrustedByOperator);
        }
        catch (Exception ex) when (OidcSupport.IsUniqueViolation(ex))
        {
            // Two first sign-ins for one address raced on the user's unique email. The retry
            // finds the account.
            return FrontendError(baseUrl, "Couldn't finish signing you in. Please try again.", club);
        }

        if (tokens.RequiresMfa)
        {
            return await SuccessRedirectAsync(session, config, http, baseUrl, tokens, club, ct);
        }

        if (!tokens.Allowed)
        {
            // An unlinked sign-in with no usable address is refused here, as it was before the link.
            return FrontendError(
                baseUrl, emailNotVerified && !email.Contains('@') ? noEmailMessage : "You are not a member of this club.", club);
        }

        return await SuccessRedirectAsync(session, config, http, baseUrl, tokens, club, ct);
    }

    /// <summary>
    /// Where the browser goes once a sign-in has an outcome: the tokens or the MFA challenge in the
    /// fragment, which is what every deployment gets unless it turned the code handoff on, in which
    /// case only a single-use code travels (see <see cref="SocialHandoff"/>).
    /// </summary>
    internal static Task<string> SuccessRedirectAsync(
        IDocumentSession session, IConfiguration config, HttpContext http, string baseUrl, Tokens tokens,
        string club, CancellationToken ct)
    {
        if (SocialHandoff.Enabled(config))
        {
            return SocialHandoff.RedirectAsync(
                session, http, baseUrl,
                new SocialHandoffOutcome(tokens.Token, tokens.Refresh, tokens.RequiresMfa, tokens.MfaChallenge, club), ct);
        }

        return Task.FromResult(tokens.RequiresMfa
            ? FrontendMfaCallback(baseUrl, tokens.MfaChallenge!, club)
            : FrontendCallback(baseUrl, tokens.Token, tokens.Refresh, club));
    }
}

/// <summary>
/// A user's profile details gathered from a social sign-in (birthday, photo, location). Global,
/// keyed to the user — kept separate from the core User so identity stays lean.
/// </summary>
public class SocialProfile
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string? Name { get; set; }
    public string? PhotoUrl { get; set; }

    /// <summary>As provided by the provider (e.g. Facebook returns MM/DD/YYYY).</summary>
    public string? Birthday { get; set; }
    public string? Location { get; set; }

    /// <summary>Which provider last populated this (e.g. "facebook", "linkedin").</summary>
    public string? Source { get; set; }

    /// <summary>
    /// The fields (property names) whose current value Facebook supplied. A field another provider
    /// overwrote is not listed. Null on a row written before this was tracked.
    /// </summary>
    public List<string>? FacebookFields { get; set; }

    /// <summary>
    /// <see cref="ExternalIdentity.KeyOf"/> of the Facebook account that filled this, so a deletion
    /// request can find the profile even when no link row exists (an address the operator trusts
    /// signs in without storing one). Null on a row written before this was stored.
    /// </summary>
    public string? FacebookKey { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Which of a <see cref="SocialProfile"/>'s fields Facebook supplied.</summary>
internal static class SocialProfileFields
{
    public static readonly string[] All =
    [
        nameof(SocialProfile.Name), nameof(SocialProfile.PhotoUrl),
        nameof(SocialProfile.Birthday), nameof(SocialProfile.Location),
    ];

    private static string? ValueOf(SocialProfile sp, string field) => field switch
    {
        nameof(SocialProfile.Name) => sp.Name,
        nameof(SocialProfile.PhotoUrl) => sp.PhotoUrl,
        nameof(SocialProfile.Birthday) => sp.Birthday,
        _ => sp.Location,
    };

    /// <summary>
    /// The fields Facebook supplied. Tracked rows say so. For a row from before tracking: when
    /// Facebook wrote it last, every field it holds; otherwise only the ones no other provider
    /// supplies. Birthday comes only from Facebook. Location comes from Facebook and GitHub, so a
    /// row GitHub wrote last keeps it (it may be GitHub's), and one Google or LinkedIn wrote last
    /// loses it (they share none). Name and photo come from every provider and are kept.
    /// </summary>
    public static HashSet<string> FacebookFieldsOf(SocialProfile sp)
    {
        if (sp.FacebookFields is { } tracked)
        {
            return [.. tracked];
        }

        var set = new HashSet<string>();
        var facebookLast = sp.Source == FacebookDeletionFlow.FacebookProfileSource;
        foreach (var field in All)
        {
            if (ValueOf(sp, field) is null)
            {
                continue;
            }

            var facebooks = facebookLast || field == nameof(SocialProfile.Birthday)
                || (field == nameof(SocialProfile.Location) && sp.Source != "github");
            if (facebooks)
            {
                set.Add(field);
            }
        }

        return set;
    }

    /// <summary>Clears <paramref name="fields"/> and says whether the profile still holds anything.</summary>
    public static bool ClearAndAnyLeft(SocialProfile sp, IEnumerable<string> fields)
    {
        foreach (var field in fields)
        {
            switch (field)
            {
                case nameof(SocialProfile.Name): sp.Name = null; break;
                case nameof(SocialProfile.PhotoUrl): sp.PhotoUrl = null; break;
                case nameof(SocialProfile.Birthday): sp.Birthday = null; break;
                case nameof(SocialProfile.Location): sp.Location = null; break;
            }
        }

        sp.FacebookFields = [];
        return All.Any(f => ValueOf(sp, f) is not null);
    }
}
