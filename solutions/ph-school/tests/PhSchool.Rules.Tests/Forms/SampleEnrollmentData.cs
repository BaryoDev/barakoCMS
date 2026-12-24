using PhSchool.Rules.Forms;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>One invented learner on the enrollment form.</summary>
internal static class SampleEnrollmentData
{
    /// <param name="everyBox">Ticks all the boxes, which no real form has, to reach each of them.</param>
    public static FormObject Beef(bool everyBox = false)
    {
        FormData Choice(params string[] options) => everyBox ? List([.. options.Select(Text)]) : Text(options[0]);

        return Object(
            ("hasLrn", Choice("Yes", "No")), ("returning", Choice("No", "Yes")),
            ("learner", Object(
                ("birthCertificateNumber", Text("0000-SUBOK-0")), ("lrn", Text("999900000001")), ("lastName", Text("Dela Halimbawa")), ("firstName", Text("Maria Subok")),
                ("middleName", Text("Kathañg")), ("nameExtension", Text("II")), ("birthDate", Date(new DateOnly(2014, 2, 3))), ("birthPlace", Text("Bayan ng Halimbawa")),
                ("motherTongue", Text("Tagalog")), ("age", Number(13)), ("sex", Choice("Female", "Male")))),
            ("indigenousPeople", Object(("member", Choice("Yes", "No")), ("community", Text("Invented People")))),
            ("fourPs", Object(("beneficiary", Choice("No", "Yes")))),
            ("currentAddress", Address("1", [])), ("permanentAddress", Address("2", [("sameAsCurrent", Choice("No", "Yes"))])),
            ("father", Person("Ama")), ("mother", Person("Ina")), ("guardian", Person("Lola")),
            ("lastSchool", Object(("gradeLevel", Text("Grade 6")), ("schoolYear", Text("2026-2027")), ("name", Text("Invented Elementary School")), ("id", Text("999998")))),
            ("semester", Choice("First", "Second")),
            ("learningModalities", List([.. (everyBox
                ? new[] { "Modular (Print)", "Online", "Radio-Based Instruction", "Blended", "Modular (Digital)", "Educational Television", "Homeschooling", "Face to Face" }
                : ["Blended", "Face to Face"]).Select(Text)])));
    }

    private static FormObject Address(string house, (string Name, FormData Value)[] more) => Object(
    [
        ("street", Text($"{house} Purok")), ("streetName", Text($"Kalye {house}")), ("barangay", Text($"Halimbawa {house}")), ("municipality", Text($"Bayan {house}")),
        ("province", Text($"Lalawigan {house}")), ("country", Text("Philippines")), ("zipCode", Text($"000{house}")), .. more,
    ]);

    private static FormObject Person(string who) => Object(
        ("lastName", Text("Halimbawa")), ("firstName", Text(who)), ("middleName", Text("Subok")), ("contactNumber", Text("0999 000 0000")));
}
