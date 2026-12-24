namespace PhSchool.Rules;

/// <summary>Where a rule comes from, and how far it can be trusted.</summary>
public sealed record RuleSource(
    string Instrument,
    string? Paragraph,
    DateOnly? EffectiveFrom,
    RuleStatus Status,
    string? Url = null);

public enum RuleStatus
{
    /// <summary>Read in the text of the order itself.</summary>
    OfficialText,

    /// <summary>Read in a news story, a slide deck or a teacher's site. Not yet checked against the order.</summary>
    SecondarySource,

    /// <summary>The school decides this, not DepEd.</summary>
    SchoolPolicy,

    /// <summary>Nobody has confirmed it. The system says so wherever it uses the value.</summary>
    Assumption,
}
