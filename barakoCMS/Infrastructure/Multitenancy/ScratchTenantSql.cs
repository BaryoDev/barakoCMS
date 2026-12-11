namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The scratch rule as a condition on a tenant owned table, for a query that reads every tenant's rows and so
/// cannot ask <see cref="ScratchTenants.IsScratch"/> of each.
/// </summary>
/// <remarks>
/// A pattern and not <c>like</c>, because the prefix holds an underscore, which <c>like</c> reads as any character,
/// so a real tenant's handle would be left out with it. The pattern is anchored and has the exact length, the
/// same shape <see cref="ScratchTenants.IsScratch"/> accepts, and a test holds the two to the same answers.
/// </remarks>
internal static class ScratchTenantSql
{
    /// <summary>
    /// A condition for <c>MatchesSql</c>, true for a row of any tenant but a scratch one, with
    /// <see cref="Pattern"/> as its one parameter. <c>d</c> is the alias Marten gives the document table.
    /// </summary>
    public const string NotScratch = "d.tenant_id !~ ?";

    /// <summary>The Postgres regular expression a scratch slug matches.</summary>
    public static readonly string Pattern = $"^{ScratchTenants.Prefix}[0-9a-f]{{{ScratchTenants.SuffixLength}}}$";
}
