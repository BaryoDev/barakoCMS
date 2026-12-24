namespace PhSchool.Rules.Enrolments;

/// <summary>Completed years and months on a date.</summary>
public readonly record struct Age(int Years, int Months)
{
    /// <summary>A learner born on 29 February completes a year on 1 March when the year has no 29 February.</summary>
    public static Age On(DateOnly birthDate, DateOnly date)
    {
        if (birthDate > date)
        {
            throw new ArgumentOutOfRangeException(nameof(birthDate), "The birth date is after the date the age is counted on.");
        }

        int months = ((date.Year - birthDate.Year) * 12) + date.Month - birthDate.Month - (date.Day < birthDate.Day ? 1 : 0);
        return new Age(months / 12, months % 12);
    }
}
