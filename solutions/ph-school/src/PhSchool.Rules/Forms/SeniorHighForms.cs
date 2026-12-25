using PhSchool.Rules.Grading;

namespace PhSchool.Rules.Forms;

/// <summary>
/// What we take the end of year boxes of the senior high school forms to mean. The forms were drawn for two semesters
/// and no source says how a school with three terms fills them.
/// </summary>
public static class SeniorHighForms
{
    /// <summary>SF5A prints Regular as every subject satisfied in the first and in the second semester.</summary>
    public static readonly Setting<bool> RegularIsEverySubjectOfTheYear = new(
        "sf5a.regular", true, GradingSources.NotFound,
        "The form says Regular is every subject passed in both semesters. Whether the final grades of a year of three terms stand for that is not confirmed.");

    public static readonly Setting<bool> RemedialClassMakesRegular = new(
        "sf5a.remedial", true, GradingSources.NotFound,
        "Whether a learner who failed a subject and passed the Summer Remedial Class is Regular or Irregular is not confirmed.");

    public static readonly Setting<bool> CompletersPassedBothYearsHere = new(
        "sf5b.complete", true, GradingSources.NotFound,
        "What else than the passed subjects of Grade 11 and Grade 12 belongs to complete requirements is not confirmed.");

    public static IReadOnlyList<Setting> Settings { get; } = [RegularIsEverySubjectOfTheYear, RemedialClassMakesRegular, CompletersPassedBothYearsHere];
}
