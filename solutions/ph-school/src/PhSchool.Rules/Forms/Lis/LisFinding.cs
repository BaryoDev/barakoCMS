using PhSchool.Rules.Model;

namespace PhSchool.Rules.Forms.Lis;

/// <summary>What the person who encodes a learner in LIS needs in hand. Null or blank means the school does not have it.</summary>
public sealed record LisLearner(
    string? Lrn,
    string? LastName,
    string? FirstName,
    string? MiddleName,
    Sex? Sex,
    DateOnly? BirthDate,
    GradeLevel? GradeLevel,
    string? Section,
    DateOnly? FirstAttendance,
    string? MothersMaidenName,
    string? GuardianName,
    string? GuardianRelationship);

public enum LisSeverity
{
    /// <summary>Look at it. LIS may take it as it is.</summary>
    Warning,

    /// <summary>A DepEd guide says LIS asks for it, does not take it, or lists it as a data issue.</summary>
    Error,
}

/// <summary>One thing to put right before a learner is encoded. The text never holds a name, a birth date or an LRN.</summary>
/// <remarks>
/// <c>Place</c>: The learner's place in the list, from 1. <c>Others</c>: The places of the learners it clashes with.
/// <c>Source</c>: The DepEd guide the finding rests on, or an assumption of ours.
/// </remarks>
public sealed record LisFinding(string Code, LisSeverity Severity, int Place, string Problem, string Action, RuleSource Source)
{
    public IReadOnlyList<int> Others { get; init; } = [];
}

/// <summary>Stable codes. A code is never reused for another meaning.</summary>
public static class LisCodes
{
    public const string LrnMissing = "LIS-LRN-MISSING";
    public const string LrnMalformed = "LIS-LRN-MALFORMED";
    public const string LrnTwice = "LIS-LRN-TWICE";
    public const string LastNameMissing = "LIS-LAST-NAME-MISSING";
    public const string FirstNameMissing = "LIS-FIRST-NAME-MISSING";
    public const string MiddleNameMissing = "LIS-MIDDLE-NAME-MISSING";
    public const string NameTooShort = "LIS-NAME-TOO-SHORT";
    public const string NameHasDigit = "LIS-NAME-HAS-DIGIT";
    public const string NameHasMark = "LIS-NAME-HAS-MARK";
    public const string NameIsPlaceholder = "LIS-NAME-IS-PLACEHOLDER";
    public const string NameHasExtension = "LIS-NAME-HAS-EXTENSION";
    public const string SexMissing = "LIS-SEX-MISSING";
    public const string BirthDateMissing = "LIS-BIRTH-DATE-MISSING";
    public const string BirthDateTooLate = "LIS-BIRTH-DATE-TOO-LATE";
    public const string BirthDateUnlikely = "LIS-BIRTH-DATE-UNLIKELY";
    public const string GradeLevelMissing = "LIS-GRADE-LEVEL-MISSING";
    public const string SectionMissing = "LIS-SECTION-MISSING";
    public const string FirstAttendanceMissing = "LIS-FIRST-ATTENDANCE-MISSING";
    public const string FirstAttendanceUnlikely = "LIS-FIRST-ATTENDANCE-UNLIKELY";
    public const string MothersMaidenNameMissing = "LIS-MOTHERS-MAIDEN-NAME-MISSING";
    public const string GuardianMissing = "LIS-GUARDIAN-MISSING";
    public const string GuardianRelationshipMissing = "LIS-GUARDIAN-RELATIONSHIP-MISSING";
    public const string SamePerson = "LIS-SAME-PERSON";
    public const string MaybeSamePerson = "LIS-MAYBE-SAME-PERSON";
}
