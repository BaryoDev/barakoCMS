using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>Why part of a form is empty or chosen the way it is, for forms that have that part.</summary>
internal sealed record FormNote(string Root, string Message);

/// <summary>The values for a form, and what a person should know about them. A note never names a person.</summary>
internal sealed record FormContent(FormObject Values, IReadOnlyList<FormNote> Notes);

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

    /// <param name="root">The part of the form the heading goes to.</param>
    /// <param name="profile">Null when the school has not entered one.</param>
    public static IEnumerable<FormNote> Notes(string root, EntryReader? profile)
    {
        if (profile is null)
        {
            yield return new FormNote(root, "The school profile has not been entered, so what the form says about the school is empty.");
            yield break;
        }

        string[] missing = [.. new[] { "SchoolId", "District", "Division", "Region" }.Where(f => profile.Text(f) is null)];
        if (missing.Length > 0)
        {
            yield return new FormNote(root, $"The school profile has no {string.Join(", ", missing)}.");
        }
    }

    /// <summary>In the order the blanks print over the column: last name, first name, middle name.</summary>
    public static string FullName(Learner learner) => string.Join(", ", new[]
    {
        learner.LastName,
        string.Join(' ', new[] { learner.FirstName, learner.NameExtension }.OfType<string>()),
        learner.MiddleName,
    }.OfType<string>());
}
