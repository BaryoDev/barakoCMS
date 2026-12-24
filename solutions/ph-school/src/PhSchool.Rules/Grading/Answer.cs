namespace PhSchool.Rules.Grading;

public enum AnswerState
{
    Given,

    /// <summary>The input is good but something is still missing, so there is no answer yet.</summary>
    Held,

    /// <summary>The input is wrong, or no rule covers it.</summary>
    Refused,
}

/// <summary>An answer, or the plain reasons why there is none.</summary>
public sealed record Answer<T>
    where T : class
{
    private readonly T? _value;

    private Answer(AnswerState state, T? value, IReadOnlyList<string> reasons)
    {
        State = state;
        _value = value;
        Reasons = reasons;
    }

    public AnswerState State { get; }

    public IReadOnlyList<string> Reasons { get; }

    public bool IsGiven => State == AnswerState.Given;

    public T Value => _value ?? throw new InvalidOperationException("There is no answer. " + string.Join(" ", Reasons));

    public static Answer<T> Given(T value) => new(AnswerState.Given, value, []);

    public static Answer<T> Held(params IReadOnlyList<string> reasons) => new(AnswerState.Held, null, reasons);

    public static Answer<T> Refused(params IReadOnlyList<string> reasons) => new(AnswerState.Refused, null, reasons);

    /// <summary>The same reasons for a caller that would have answered something else.</summary>
    public Answer<TOther> NoAnswer<TOther>()
        where TOther : class =>
        State == AnswerState.Refused ? Answer<TOther>.Refused(Reasons) : Answer<TOther>.Held(Reasons);
}
