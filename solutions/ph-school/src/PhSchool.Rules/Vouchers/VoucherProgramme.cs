using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// One subsidy programme in one school year. Everything the programme office decides is here as data, so a
/// sourced value replaces an assumed one without a code change.
/// </summary>
public sealed record VoucherProgramme(string Id, string Name, SchoolYear SchoolYear)
{
    private const string NotRead = "The official text for this has not been read.";

    /// <summary>The first school year the programme may be billed for. Unknown for a programme that already ran.</summary>
    public PolicyValue<SchoolYear> FirstSchoolYear { get; init; } = PolicyValue<SchoolYear>.Unknown(NotRead);

    /// <summary>A condition on the money that a person must confirm each year, for example that funds were given.</summary>
    public string? FundingCondition { get; init; }

    public PolicyValue<IReadOnlyList<GradeLevel>> Grades { get; init; } = PolicyValue<IReadOnlyList<GradeLevel>>.Unknown(NotRead);

    /// <summary>The learner must be enrolled and attending on this date to be billed.</summary>
    public PolicyValue<IReadOnlyList<BillingCutOff>> CutOffs { get; init; } = PolicyValue<IReadOnlyList<BillingCutOff>>.Unknown(NotRead);

    public PolicyValue<IReadOnlyList<PublishedAmount>> PublishedAmounts { get; init; } = PolicyValue<IReadOnlyList<PublishedAmount>>.Unknown(NotRead);

    public PolicyValue<int> InstalmentsPerYear { get; init; } = PolicyValue<int>.Unknown(NotRead);

    public PolicyValue<IReadOnlyList<RequiredDocument>> RequiredDocuments { get; init; } = PolicyValue<IReadOnlyList<RequiredDocument>>.Unknown(NotRead);

    /// <summary>Ids of programmes a learner may not be billed under in the same year. Naming it on one side is enough.</summary>
    public PolicyValue<IReadOnlyList<string>> MayNotCombineWith { get; init; } = PolicyValue<IReadOnlyList<string>>.Unknown(NotRead);

    public PolicyValue<bool> RepeaterMayContinue { get; init; } = PolicyValue<bool>.Unknown(NotRead);

    public PolicyValue<bool> TransfereeMayContinue { get; init; } = PolicyValue<bool>.Unknown(NotRead);

    public PolicyValue<bool> LrnRequired { get; init; } = PolicyValue<bool>.Unknown(NotRead);

    public PolicyValue<bool> UsesSlots { get; init; } = PolicyValue<bool>.Unknown(NotRead);

    public PolicyValue<SubsidyCeiling> Ceiling { get; init; } = PolicyValue<SubsidyCeiling>.Unknown(NotRead);

    /// <summary>Days the government has to pay, counted from the day the documents were complete.</summary>
    public PolicyValue<int> DaysToPay { get; init; } = PolicyValue<int>.Unknown(NotRead);
}

/// <summary>A null instalment is the date for every instalment that has no date of its own.</summary>
public sealed record BillingCutOff(int? Instalment, DateOnly On);

/// <summary>An amount the programme pays for a grade. A grade may have several, for example by region.</summary>
public sealed record PublishedAmount(GradeLevel GradeLevel, Centavos Amount, string Label);

/// <remarks>
/// <para><c>Kind</c>: The same short code the school files the document under. It appears in messages.</para>
/// <para><c>EveryYear</c>: True when a new one is needed each school year.</para>
/// <para><c>Source</c>: Set when this document has a source of its own, better than the list it stands in.</para>
/// <para><c>LowestGrade</c>: A learner below this grade cannot have it yet. Null when every grade needs it.</para>
/// </remarks>
public sealed record RequiredDocument(string Kind, bool EveryYear, RuleSource? Source = null, GradeLevel? LowestGrade = null);

public enum SubsidyCeiling
{
    TuitionOnly,
    TuitionAndOtherFees,
}

/// <summary>Settings that do not belong to one programme.</summary>
public sealed record VoucherCheckSettings
{
    public PolicyValue<int> LrnDigits { get; init; } = PolicyValue<int>.Assumed(
        12, "Learner reference numbers are taken to have 12 digits.");

    /// <summary>How many days after a cut-off a school has to make the bill, before the check asks where it is.</summary>
    public PolicyValue<int> DaysToBill { get; init; } = PolicyValue<int>.Assumed(
        30, "No official text that was read here says how soon after the cut-off a bill must be made.");

    /// <summary>Outside these ages a birth date was probably typed wrong. It is no rule on who may enrol.</summary>
    public PolicyValue<AgeRange> LearnerAges { get; init; } = PolicyValue<AgeRange>.Assumed(
        new AgeRange(3, 50), "The ages are only a guess at what a typing mistake looks like.");

    /// <summary>
    /// How many recorded school days in a row, without one day present, count as not attending. It keeps a
    /// sick week, or a month that has only started, from being reported.
    /// </summary>
    public PolicyValue<int> AbsentDaysThatCount { get; init; } = PolicyValue<int>.Known(
        10,
        new RuleSource("School setting", null, null, RuleStatus.SchoolPolicy),
        "The school may change this.");
}

/// <summary>Ages in years that a learner can have in the year the school year starts, both included.</summary>
public sealed record AgeRange(int Youngest, int Oldest);
