using Marten;

namespace PhSchool.Module.Loading;

/// <summary>A lock on something of one school, held until the write commits or fails.</summary>
/// <remarks>Not the lock a hook context gives: an endpoint that compares before it writes has to hold the same one as the hook.</remarks>
internal static class SchoolLock
{
    public static async Task HoldAsync(IDocumentSession session, string key, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"phschool:{session.TenantId.Length}:{session.TenantId}:{key}");
    }
}
