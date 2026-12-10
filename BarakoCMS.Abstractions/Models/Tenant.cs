using System.Text.Json.Serialization;

namespace barakoCMS.Models;

/// <summary>
/// A tenant in a multi-tenant deployment: what routing and administration need. A global document
/// (not itself tenant-scoped). Single-tenant deployments run under <see cref="DefaultSlug"/>.
/// </summary>
/// <remarks>
/// The public profile a tenant used to carry here lives in the tenant's <c>site</c> entry, where it
/// grows by adding a field instead of a property. The obsolete members below are still read from a
/// document stored before <c>migrations/4.6.0/tenant-profile-to-site.sql</c> moved its values. The
/// core no longer sets them, and blanks one only when a tenant update asks it to.
/// </remarks>
public class Tenant
{
    public Guid Id { get; set; }

    /// <summary>URL-safe public identifier / handle, used to route to the tenant (the path segment).</summary>
    public string Slug { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    [Obsolete("Moved to the Logo field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? LogoUrl { get; set; }

    [Obsolete("Moved to the About field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? About { get; set; }

    /// <summary>Human-readable location label, e.g. a city.</summary>
    [Obsolete("Moved to the Location field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? Location { get; set; }

    /// <summary>
    /// Optional absolute URL that opens the location in a maps app. Validated as http or https on
    /// write by releases before 4.6.0, which is the only time it was written.
    /// </summary>
    [Obsolete("Moved to the LocationUrl field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? LocationUrl { get; set; }

    /// <summary>A social handle, e.g. "@acmeclub".</summary>
    [Obsolete("Moved to the SocialHandle field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? SocialHandle { get; set; }

    [Obsolete("Moved to the Email field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? Email { get; set; }

    /// <summary>
    /// Absolute contact URL. Validated as http or https on write by releases before 4.6.0, which is
    /// the only time it was written.
    /// </summary>
    [Obsolete("Moved to the ContactUrl field of the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public string? ContactUrl { get; set; }

    /// <summary>Freeform branding (theme color, etc.) resolved by the host/UI.</summary>
    [Obsolete("A site's colours and theme belong in the tenant's site entry. Removal planned for barakoCMS 7.0.")]
    public Dictionary<string, string> Branding { get; set; } = new();

    /// <summary>
    /// Domains this tenant answers on, so a client can use their own address rather than a
    /// subdomain. A domain belongs to exactly one tenant.
    /// </summary>
    /// <remarks>
    /// Store the bare host, e.g. "abc.com". A leading "www." is ignored on both sides of the match,
    /// so listing it separately is unnecessary and listing only "www.abc.com" still matches
    /// "abc.com". Empty for a tenant reached by subdomain or by the X-Tenant header.
    /// </remarks>
    public List<string> Domains { get; set; } = new();

    /// <summary>
    /// Whether the tenant is served. Read once, when a request is resolved to this tenant, and by
    /// every background pass that visits tenants.
    /// </summary>
    public TenantStatus Status { get; set; } = TenantStatus.Active;

    /// <summary>
    /// Applies the <c>IsActive</c> flag of a stored document, and only to suspend: false on an Active
    /// tenant makes it Suspended. A true flag changes nothing, so it never overrules a stored
    /// Status. Read only, so the flag is never written back.
    /// </summary>
    [JsonInclude, JsonPropertyName("IsActive")]
    private bool StoredIsActive
    {
        set
        {
            if (!value && Status == TenantStatus.Active)
            {
                Status = TenantStatus.Suspended;
            }
        }
    }

    /// <summary>Who may join this tenant by signing themselves up. <see cref="TenantSignUp.NotSet"/> keeps the behaviour from before the policy existed.</summary>
    public TenantSignUp SignUp { get; set; } = TenantSignUp.NotSet;

    /// <summary>The role a person who signs up under <see cref="TenantSignUp.Open"/> is given in this tenant.</summary>
    public Guid? SignUpRoleId { get; set; }

    /// <summary>How members of this tenant sign in: a second factor, the methods allowed, the session length.</summary>
    public TenantSignInPolicy SignIn { get; set; } = new();

    /// <summary>
    /// How often a person may submit to this tenant anonymously, today by registering. Unset keeps the
    /// deployment's registration limit. It applies only while <see cref="SignUp"/> is Open, since only
    /// then does a registration join this tenant.
    /// </summary>
    public TenantSubmissionPolicy Submission { get; set; } = new();

    /// <summary>
    /// The <see cref="TenantAccount"/> that owns this tenant. Null means the implicit default account, which
    /// is what every tenant stored before accounts existed has.
    /// </summary>
    public Guid? AccountId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Where an erase of this tenant has got to, or null when none has started. It sits on the tenant's
    /// own row, which an erase keeps as a tombstone (<see cref="TenantStatus.Erased"/>), so a call that
    /// stopped halfway finds it and carries on, and the counts outlive the erase.
    /// </summary>
    public TenantErasure? Erasure { get; set; }

    /// <summary>The implicit tenant that existing single-tenant data and non-handle requests use.</summary>
    public const string DefaultSlug = "default";
}

/// <summary>Whether a tenant is served.</summary>
/// <remarks>Stored as its number, so the values are fixed.</remarks>
public enum TenantStatus
{
    /// <summary>Served: delivery, authoring, sign in and scheduled work.</summary>
    Active = 0,

    /// <summary>
    /// Switched off for now. Delivery answers 404, authoring 403, no token or key is honoured, and
    /// scheduled work waits until the tenant is Active again.
    /// </summary>
    Suspended = 1,

    /// <summary>Refused exactly as Suspended is, kept apart so an operator can say the data is kept and nothing more.</summary>
    Archived = 2,

    /// <summary>
    /// The tenant was erased. The row stays as a tombstone that holds the slug, this status and the
    /// erase counts and nothing else, and every request to the slug is refused as it is for Archived.
    /// It is never set by a save: only an erase writes it, and creating a tenant with the slug replaces it.
    /// </summary>
    Erased = 3,
}

/// <summary>Who may join a tenant through registration, social sign-in or an invitation.</summary>
/// <remarks>Stored as its number, so the values are fixed.</remarks>
public enum TenantSignUp
{
    /// <summary>
    /// What every tenant did before the policy existed: registration and social sign-in create an
    /// account with no membership here, and an administrator adds members.
    /// </summary>
    NotSet = 0,

    /// <summary>Nobody signs themselves up, and an invitation cannot create an account. An existing account can still be added.</summary>
    Closed = 1,

    /// <summary>Nobody signs themselves up. An administrator's invitation is the way in.</summary>
    InviteOnly = 2,

    /// <summary>Anyone who signs up joins as a member with <see cref="Tenant.SignUpRoleId"/>.</summary>
    Open = 3,
}

/// <summary>
/// A tenant's submission policy: the rate limit anonymous submissions to it are held to, and what
/// they are counted by. Registration is the first submission that reads it. The default is what a
/// tenant had before the policy existed, which is the deployment's registration limit per client
/// address.
/// </summary>
public class TenantSubmissionPolicy
{
    /// <summary>
    /// The name of a policy under <c>RateLimiting:Policies</c>, which sets how many submissions in how
    /// long. Null keeps the deployment's registration limit.
    /// </summary>
    public string? RateLimit { get; set; }

    /// <summary>What <see cref="RateLimit"/> counts a submission against. It does nothing while no limit is named.</summary>
    public TenantSubmissionPartition Partition { get; set; } = TenantSubmissionPartition.Address;
}

/// <summary>What a tenant's named submission limit counts a submission against.</summary>
/// <remarks>Stored as its number, so the values are fixed.</remarks>
public enum TenantSubmissionPartition
{
    /// <summary>
    /// The client address. Behind a renderer that holds the renderer key, the visitor address it
    /// forwards in <c>X-Barako-Visitor-IP</c>, so one visitor's attempts do not use up another's.
    /// </summary>
    Address = 0,

    /// <summary>Every submission to the tenant together, whoever sends it.</summary>
    Tenant = 1,
}

/// <summary>
/// A tenant's rules for signing in. Each is checked when a token for the tenant is issued, on top of
/// what the deployment and the member's roles already require, so the strictest applies. The
/// defaults are what a tenant did before the policy existed.
/// </summary>
public class TenantSignInPolicy
{
    public const string Password = "password";
    public const string Otp = "otp";
    public const string Social = "social";
    public const string MagicLink = "magic-link";
    public const string Passkey = "passkey";

    /// <summary>The methods <see cref="Methods"/> may name.</summary>
    public static readonly IReadOnlyList<string> KnownMethods = [Password, Otp, Social, MagicLink, Passkey];

    /// <summary>Every member needs a second factor here, whatever their roles.</summary>
    public bool RequireMfa { get; set; }

    /// <summary>A member holding one of these roles needs a second factor here, as if the role required it.</summary>
    public List<Guid> MfaRoleIds { get; set; } = new();

    /// <summary>
    /// The ways to start a sign-in here. Empty allows every built-in method that existed before
    /// <c>passkey</c> did, which is the same as it allowed then. <c>passkey</c> and a method a module
    /// adds through <c>ISignInMethod</c> are allowed only when named here.
    /// </summary>
    public List<string> Methods { get; set; } = new();

    /// <summary>
    /// The longest a refresh token minted for this tenant lives, in minutes, when shorter than the
    /// deployment's seven days. An access token is cut to it too when it is shorter than fifteen
    /// minutes. Null is the deployment's length.
    /// </summary>
    public int? SessionMinutes { get; set; }

    /// <summary>Whether <paramref name="method"/> may start a sign-in here.</summary>
    public bool Allows(string method) =>
        Methods.Contains(method, StringComparer.OrdinalIgnoreCase)
        || (Methods.Count == 0 && !string.Equals(method, Passkey, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether an emailed sign-in link may start a sign-in here. Links were gated by <c>otp</c> before
    /// they had an id of their own, so a stored list that names <c>otp</c> and not <c>magic-link</c>
    /// keeps working. A tenant that names neither refuses links, and an empty list allows them.
    /// </summary>
    public bool AllowsMagicLink() => Allows(MagicLink) || Allows(Otp);

    /// <summary>Whether <paramref name="method"/> is named in <see cref="Methods"/>. An empty list names nothing.</summary>
    public bool AllowsExplicitly(string method) =>
        Methods.Contains(method, StringComparer.OrdinalIgnoreCase);
}

/// <summary>An erase of a tenant that has started and not finished.</summary>
public sealed class TenantErasure
{
    /// <summary>When the first call started.</summary>
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The user who made the first call.</summary>
    public Guid StartedBy { get; set; }

    /// <summary>Set when the last commit of the erase went through. Null while it is under way.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// People whose only membership was this tenant, counted before the memberships went. Their user
    /// rows (email, password hash) are not removed, since a person is not a tenant's data, so this says
    /// how many remain. Null until counted.
    /// </summary>
    public long? PeopleKept { get; set; }

    /// <summary>Set once the whole-tenant CDN purge went out (or the tenant had no CDN purge set up).</summary>
    public DateTime? CdnPurgedAt { get; set; }

    /// <summary>Rows removed so far, by table. Counts only, never a row's content.</summary>
    public Dictionary<string, long> Deleted { get; set; } = new();
}
