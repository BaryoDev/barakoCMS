namespace PhSchool.Rules.Vouchers;

/// <summary>One programme setting, with where it came from. It may be unknown, and then nothing is guessed.</summary>
public abstract record PolicyValue(bool IsKnown, RuleSource Source, string Note)
{
    /// <summary>Only text read in the order itself, or a rule the school set for itself, may call a record wrong.</summary>
    public bool MaySupportAnError =>
        IsKnown && Source.Status is (RuleStatus.OfficialText or RuleStatus.SchoolPolicy);
}

public sealed record PolicyValue<T> : PolicyValue
{
    private readonly T _value;

    private PolicyValue(bool isKnown, T value, RuleSource source, string note)
        : base(isKnown, source, note)
    {
        _value = value;
    }

    public T Value => IsKnown ? _value : throw new InvalidOperationException("This setting is not known. " + Note);

    public static PolicyValue<T> Known(T value, RuleSource source, string note = "") => new(true, value, source, note);

    public static PolicyValue<T> Assumed(T value, string note) => new(true, value, AssumedSource, note);

    public static PolicyValue<T> Unknown(string note) => new(false, default!, AssumedSource, note);

    private static RuleSource AssumedSource => new("No official text read yet", null, null, RuleStatus.Assumption);
}
