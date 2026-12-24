using PhSchool.Rules;

namespace PhSchool.Module.Features;

/// <summary>Where a rule was read and how sure that is, for the person reading an answer.</summary>
internal sealed record RuleReference(string Title, string? Paragraph, string Status, string? Url)
{
    public static RuleReference? From(RuleSource? source) =>
        source is null ? null : new RuleReference(source.Instrument, source.Paragraph, source.Status.ToString(), source.Url);
}
