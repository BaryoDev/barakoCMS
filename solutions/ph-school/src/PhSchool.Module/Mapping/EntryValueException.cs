namespace PhSchool.Module.Mapping;

/// <summary>What is stored cannot be turned into a whole, correct answer. The request itself was right.</summary>
public class UnreadableRecordException(string message) : Exception(message);

/// <summary>
/// A stored entry holds something the rules cannot read. It names the entry and the field and never
/// the value, which may be a child's.
/// </summary>
public sealed class EntryValueException(Guid entryId, string contentType, string field, string problem)
    : UnreadableRecordException($"The {contentType} entry {entryId} cannot be read: field '{field}' {problem}.")
{
    public Guid EntryId { get; } = entryId;

    public string ContentType { get; } = contentType;

    public string Field { get; } = field;

    /// <summary>The same for an entry not stored yet, which has no id to name.</summary>
    public string FieldMessage { get; } = $"Field '{field}' {problem}.";
}
