namespace PhSchool.Rules.Enrolments;

/// <summary>The learner reference number. Only its format is checked. Nothing here can tell if DepEd issued it.</summary>
public static class Lrn
{
    public const int Length = 12;

    public static bool HasValidFormat(string lrn) => lrn.Length == Length && lrn.All(char.IsAsciiDigit);
}
