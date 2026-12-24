using barakoCMS.Models;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the enrolment form a family fills in, BEEF. What the school knows of the learner is on it, and the family writes the rest.</summary>
internal static class EnrolmentForm
{
    private const string ForTheFamily = "It is not kept here, so the family writes it.";
    private const string OneName = "The school keeps the name of a parent or guardian as one line, and the form wants it in parts. The family writes it.";

    private static readonly string[] Asked =
        ["returning", "indigenousPeople", "fourPs", "currentAddress", "permanentAddress", "father", "mother", "guardian", "lastSchool", "semester", "learningModalities"];

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(["learner", "hasLrn", .. Asked], StringComparer.Ordinal);

    /// <param name="learner">The learner.</param>
    /// <param name="shown">What the caller may see of the entry of the learner.</param>
    public static FormContent Of(Learner learner, EntryReader shown)
    {
        var values = Object(
        [
            ("learner", Object(
                ("lrn", Text(learner.Lrn)),
                ("lastName", Text(learner.LastName)), ("firstName", Text(learner.FirstName)), ("middleName", Text(learner.MiddleName)),
                ("nameExtension", Text(learner.NameExtension)), ("birthDate", Date(learner.BirthDate)), ("sex", Text(learner.Sex.ToString())),
                ("motherTongue", Text(shown.Text("MotherTongue"))), ("age", Blank), ("birthPlace", Blank), ("birthCertificateNumber", Blank))),
            ("hasLrn", Text(learner.Lrn is null ? "No" : "Yes")),
            .. Asked.Select(part => (part, Blank)),
        ]);
        return new FormContent(
            values,
            [new("learner", "Only what the school knows of the learner is on it. The family checks that, writes the rest and signs.")],
            [
                new("learner.lrn", "The learner has no LRN yet."),
                new("learner.middleName", "No middle name is recorded for the learner."),
                new("learner.nameExtension", "No name extension is recorded for the learner."),
                new("learner.motherTongue", "The mother tongue is not on record, or you may not see it."),
                new("learner.age", "The form does not say the age on which day, so the family writes it."),
                new("learner", ForTheFamily),
                new("father", OneName), new("mother", OneName), new("guardian", OneName),
                new("currentAddress", "The school keeps an address as one line, and the form wants it in parts. The family writes it."),
                .. Asked.Where(p => p is not ("father" or "mother" or "guardian" or "currentAddress")).Select(p => new FormNote(p, ForTheFamily)),
            ]);
    }
}
