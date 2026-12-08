using Marten;

namespace BarakoCMS.Import;

/// <summary>
/// Keeping an analyzed sheet and finding it again. Both routes go through here, so what makes an id
/// answer 404 is written once.
/// </summary>
internal static class SheetKeeper
{
    /// <summary>How long a kept sheet can be imported. Past it the id answers as if it never existed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private const int MaxFileNameLength = 255;

    /// <summary>
    /// Stores the sheet in the session's tenant and saves. The owner keeps at most
    /// <paramref name="maxPerOwner"/> sheets: the oldest go first, so a loop of analyze calls cannot
    /// fill the table with files nobody imports.
    /// </summary>
    public static async Task<StoredSheet> KeepAsync(
        IDocumentSession session, Guid owner, string fileName, byte[] content, int maxPerOwner,
        DateTimeOffset now, CancellationToken ct)
    {
        var sheet = new StoredSheet
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            FileName = fileName.Length > MaxFileNameLength ? fileName[..MaxFileNameLength] : fileName,
            Content = content,
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
        };

        var evicted = await session.Query<StoredSheet>()
            .Where(s => s.OwnerUserId == owner)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => s.Id)
            .Skip(Math.Max(maxPerOwner - 1, 0))
            .ToListAsync(ct);
        foreach (var id in evicted)
            session.Delete<StoredSheet>(id);

        session.Store(sheet);
        await session.SaveChangesAsync(ct);
        return sheet;
    }

    /// <summary>
    /// The caller's own unexpired sheet in the session's tenant, or null. An unknown id, one that is
    /// not a guid, another tenant's, another user's and an expired one all come back the same, so a
    /// caller cannot tell which of them it holds.
    /// </summary>
    public static async Task<StoredSheet?> FindAsync(
        IQuerySession session, string? id, Guid owner, DateTimeOffset now, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var sheetId))
            return null;

        var sheet = await session.LoadAsync<StoredSheet>(sheetId, ct);
        return sheet is not null && sheet.OwnerUserId == owner && sheet.ExpiresAt > now ? sheet : null;
    }

    /// <summary>Removes the sheet from the session's tenant. Deleting one already gone is not an error.</summary>
    public static async Task DiscardAsync(IDocumentSession session, Guid id, CancellationToken ct)
    {
        session.Delete<StoredSheet>(id);
        await session.SaveChangesAsync(ct);
    }
}
