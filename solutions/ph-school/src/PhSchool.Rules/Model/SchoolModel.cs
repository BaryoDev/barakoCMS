namespace PhSchool.Rules.Model;

/// <summary>Kindergarten is 0. Grades 1 to 12 are 1 to 12.</summary>
public readonly record struct GradeLevel
{
    public GradeLevel(int value)
    {
        if (value is < 0 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "A grade level is 0 (kindergarten) to 12.");
        }

        Value = value;
    }

    public int Value { get; }

    public override string ToString() => Value == 0 ? "Kindergarten" : $"Grade {Value}";
}

/// <summary>A school year named by the calendar year it starts in: 2027 is SY 2027-2028.</summary>
public readonly record struct SchoolYear(int StartYear)
{
    public override string ToString() => $"{StartYear}-{StartYear + 1}";
}

public enum Sex
{
    Male,
    Female,
}

public sealed record School(string Id, string Name, string? Region, string? Division, string? District);

/// <summary>A learner. <c>Lrn</c> is the 12 digit learner reference number, null until DepEd issues one.</summary>
public sealed record Learner(
    string Id,
    string? Lrn,
    string LastName,
    string FirstName,
    string? MiddleName,
    string? NameExtension,
    Sex Sex,
    DateOnly BirthDate);

public sealed record Section(string Id, string Name, GradeLevel GradeLevel, SchoolYear SchoolYear, string? AdviserName)
{
    /// <summary>Senior high school only, in the words the school wants on its forms.</summary>
    public string? TrackStrand { get; init; }
}

public enum EnrolmentStatus
{
    Applied,
    Assessed,
    Enrolled,
    TransferredOut,
    Dropped,
    Completed,
    Cancelled,
}

/// <summary>
/// One learner in one school year. <c>EnrolledOn</c> is the first day the learner counts as enrolled and
/// <c>LeftOn</c> is the last, both counted. <c>LeftOn</c> is null while the learner has not left. A learner
/// who leaves and comes back has an enrolment for each stay.
/// </summary>
public sealed record Enrolment(
    string Id,
    string LearnerId,
    SchoolYear SchoolYear,
    GradeLevel GradeLevel,
    string? SectionId,
    EnrolmentStatus Status,
    DateOnly? EnrolledOn,
    DateOnly? LeftOn);
