namespace MyBarakoService;

/// <summary>Writes a result back to barakoCMS.</summary>
public interface IResultWriter
{
    /// <summary>
    /// Creates one entry of <paramref name="contentType"/>. <paramref name="messageId"/> goes out as
    /// the <c>Idempotency-Key</c>, so a repeat of the same message makes no second entry.
    /// </summary>
    Task WriteAsync(string contentType, IReadOnlyDictionary<string, object> data, Guid messageId, string tenant, CancellationToken ct);
}
