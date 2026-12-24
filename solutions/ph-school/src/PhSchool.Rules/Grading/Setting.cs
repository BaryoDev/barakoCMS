#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>One grading rule kept as data, with its name in docs/grading.md and where it came from.</summary>
/// <param name="OpenQuestion">What nobody has confirmed yet, or null when the source settles it.</param>
public abstract record Setting(string Key, RuleSource Source, string? OpenQuestion)
{
    public bool IsOpen => OpenQuestion is not null;
}

public sealed record Setting<T>(string Key, T Value, RuleSource Source, string? OpenQuestion = null)
    : Setting(Key, Source, OpenQuestion)
{
    /// <summary>The school's own choice. The question stays open, because the choice does not answer it.</summary>
    public Setting<T> Choose(T value, RuleSource source) => this with { Value = value, Source = source };
}

/// <summary>An open setting that this answer was worked out with.</summary>
public sealed record AssumptionInForce(string Key, string Question)
{
    internal static IReadOnlyList<AssumptionInForce> From(IEnumerable<Setting?> used) =>
        [.. used.Where(setting => setting is { IsOpen: true })
            .Select(setting => new AssumptionInForce(setting!.Key, setting.OpenQuestion!))
            .DistinctBy(assumption => assumption.Key)];
}

/// <summary>A different whole grade that another answer to an open question gives for the same scores.</summary>
/// <param name="Passed">Whether that grade passes. Null for a grade that nobody passes or fails with, such as a term grade.</param>
public sealed record OtherReading(string Key, string Choice, int Grade, bool? Passed = null);
