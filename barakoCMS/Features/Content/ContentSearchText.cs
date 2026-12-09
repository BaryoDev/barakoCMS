using Marten;

namespace barakoCMS.Features.Content;

/// <summary>The text anonymous search matches, for a write to an existing entry.</summary>
internal static class ContentSearchText
{
    /// <summary>The entry's Public values, as stored with the write.</summary>
    public static async Task<string> BuildAsync(
        IQuerySession session, string contentType, Dictionary<string, object> data, CancellationToken ct)
    {
        var definition = await barakoCMS.Infrastructure.Services.AccountContentTypes.ResolveAsync(session, contentType, ct);

        var publicFields = definition?.Fields
            .Where(barakoCMS.Core.Validation.PublicFields.InSearchText)
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return barakoCMS.Core.Validation.SearchTextBuilder.Build(data, publicFields);
    }
}
