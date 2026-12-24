using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>Something to know about a part of a form. The part is a path without row numbers, such as <c>boys.lrn</c>.</summary>
internal sealed record FormNote(string Part, string Message);

/// <summary>The values for a form, and what a person should know about them. A note never names a person.</summary>
/// <param name="Notes">Said whenever the form has the part.</param>
/// <param name="WhyBlank">Said only when something in the part came out blank.</param>
internal sealed record FormContent(FormData Values, IReadOnlyList<FormNote> Notes, IReadOnlyList<FormNote> WhyBlank);

/// <summary>What every form says about the school.</summary>
internal static class SchoolHeading
{
    /// <param name="profile">Null when the school has not entered one.</param>
    public static FormData Of(EntryReader? profile) => profile is null
        ? Blank
        : Object(
            ("name", Text(profile.RequiredText("Name"))),
            ("id", Text(profile.Text("SchoolId"))),
            ("district", Text(profile.Text("District"))),
            ("division", Text(profile.Text("Division"))),
            ("region", Text(profile.Text("Region"))));

    public static FormData Head(EntryReader? profile) => Text(SchoolMapper.ToName(profile?.Text("SchoolHead")));

    /// <param name="root">The part of the form the heading goes to.</param>
    /// <param name="profile">Null when the school has not entered one.</param>
    public static IEnumerable<FormNote> WhyBlank(string root, EntryReader? profile)
    {
        yield return new FormNote("schoolHead", "The school profile names no school head.");
        if (profile is null)
        {
            yield return new FormNote(root, "The school profile has not been entered, so what the form says about the school is empty.");
            yield break;
        }

        foreach (var (field, part) in new[] { ("SchoolId", "id"), ("District", "district"), ("Division", "division"), ("Region", "region") })
        {
            yield return new FormNote($"{root}.{part}", $"The school profile has no {field}.");
        }
    }

    /// <summary>In the order the blanks print over the column: last name, first name, middle name.</summary>
    public static string FullName(Learner learner) => string.Join(", ", new[]
    {
        learner.LastName,
        string.Join(' ', new[] { learner.FirstName, learner.NameExtension }.OfType<string>()),
        learner.MiddleName,
    }.OfType<string>());

    public static EntryReader? Read(barakoCMS.Models.Content? profile) => profile is null ? null : new EntryReader(profile, SchoolTypes.Profile);
}
