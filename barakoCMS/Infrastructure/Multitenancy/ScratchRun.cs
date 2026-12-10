using System.Security.Cryptography;
using System.Text;

namespace barakoCMS.Infrastructure.Multitenancy;

internal enum ScratchRunState
{
    /// <summary>The run is going, or its host died. It is cleaned once <see cref="ScratchRun.LeaseUntil"/> has passed.</summary>
    Running,

    /// <summary>The run ended and its rows were not all removed. The janitor finishes the clean up.</summary>
    Cleaning,
}

/// <summary>
/// The ledger of one scratch tenant: written, and committed, before anything is written under the
/// scratch slug, and removed only after a recount finds no row left.
/// </summary>
/// <remarks>
/// Not a tenant's document. It sits in the one table every tenant shares, because the janitor has to
/// find the rows of a run whose process died, and the counts that admit a run are deployment wide.
/// A crash can leave a ledger row with rows behind it, and never rows with no ledger row.
/// </remarks>
internal sealed class ScratchRun
{
    public Guid Id { get; set; }

    /// <summary>The scratch slug, which passes <see cref="ScratchTenants.IsScratch"/>.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>The real tenant the run was started for. One run at a time for each.</summary>
    public string RealTenant { get; set; } = string.Empty;

    public Guid? StartedBy { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    /// <summary>When the run is taken to be dead if it is still in the ledger: its start, the run timeout and a grace period.</summary>
    public DateTimeOffset LeaseUntil { get; set; }

    public ScratchRunState State { get; set; }
}

/// <summary>The advisory lock keys of the scratch tenant code, which an erase of a tenant never takes.</summary>
internal static class ScratchLocks
{
    /// <summary>Held while a run is counted against the limits and written to the ledger.</summary>
    public static long Admit { get; } = KeyOf("barakocms:config-test:admit");

    /// <summary>Held for the life of a run, and by the janitor while it cleans the slug, so two of them never clean one slug together.</summary>
    public static long ForSlug(string slug) => KeyOf($"barakocms:config-test:{slug}");

    private static long KeyOf(string text) => BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
