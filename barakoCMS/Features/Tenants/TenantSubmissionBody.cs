using barakoCMS.Features.Accounts;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;

namespace barakoCMS.Features.Tenants;

/// <summary>A tenant's submission policy as the API reads and writes it. See <see cref="TenantSubmissionPolicy"/>.</summary>
internal sealed class TenantSubmissionBody
{
    /// <summary>The name of a policy under <c>RateLimiting:Policies</c>, or null to keep the registration limit.</summary>
    public string? RateLimit { get; set; }

    public TenantSubmissionPartition Partition { get; set; } = TenantSubmissionPartition.Address;

    public static TenantSubmissionBody From(TenantSubmissionPolicy p) => new()
    {
        RateLimit = p.RateLimit,
        Partition = p.Partition,
    };

    public TenantSubmissionPolicy ToPolicy() => new()
    {
        RateLimit = string.IsNullOrWhiteSpace(RateLimit) ? null : RateLimit.Trim(),
        Partition = Partition,
    };

    /// <summary>Whether a saved policy differs from the one stored, for the audit entry.</summary>
    public static bool Differs(TenantSubmissionPolicy? stored, TenantSubmissionPolicy sent) =>
        stored is null || stored.RateLimit != sent.RateLimit || stored.Partition != sent.Partition;

    /// <summary>
    /// Whether a caller may save <paramref name="sent"/> over <paramref name="stored"/>. Leaving it out
    /// or sending what is stored is open to anyone who may write the tenant, so a read then write
    /// round trip works. A change is for a caller who manages every account: the named limit is
    /// the operator's, and a tenant owner must not be able to loosen the limit on its own sign-ups.
    /// </summary>
    public static bool MayBeSetBy(AccountReach reach, TenantSubmissionPolicy? stored, TenantSubmissionBody? sent) =>
        sent is null || reach.IsGlobal || !Differs(stored, sent.ToPolicy());

    /// <summary>
    /// Why the sent name cannot be used, or null. A name the tenant already holds is not checked again,
    /// so a tenant whose policy was removed from configuration can still be saved.
    /// </summary>
    public string? NameRefusal(IConfiguration configuration, TenantSubmissionPolicy stored) =>
        string.Equals(ToPolicy().RateLimit, stored.RateLimit, StringComparison.Ordinal) ? null : Refusal(configuration, RateLimit);

    /// <summary>
    /// Why <paramref name="name"/> cannot be a tenant's submission limit, or null when it can. It has
    /// to be a policy the deployment defines under <c>RateLimiting:Policies</c>, and one that counts
    /// by IP, since a sign-up has no user or API key to count by.
    /// </summary>
    /// <remarks>The name is not echoed: it is whatever the caller sent.</remarks>
    public static string? Refusal(IConfiguration configuration, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var wanted = name.Trim();
        var policy = RateLimitSetup.Read(configuration).Policies
            .FirstOrDefault(p => string.Equals(p.Name, wanted, StringComparison.Ordinal));

        if (policy is null)
        {
            return $"rateLimit names no policy defined under {RateLimitSetup.Section}:Policies. A name has to match one exactly, case included.";
        }

        return policy.PartitionBy == RateLimitPartitionBy.Ip
            ? null
            : "rateLimit names a policy that counts by user or API key, and a sign-up has neither. Name one that counts by IP.";
    }
}
