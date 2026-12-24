using PhSchool.Rules.Forms;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Invented people, schools and grades. Nothing here is worked out from anything else.</summary>
internal static class SampleBlankData
{
    private static readonly string[] Areas =
    [
        "filipino", "english", "mathematics", "science", "aralingPanlipunan", "valuesEducation",
        "technologyAndLivelihood", "mapeh", "musicAndArts", "physicalEducationAndHealth",
    ];

    private static readonly string[] Rows =
        ["promoted", "conditional", "retained", "didNotMeetExpectations", "fairlySatisfactory", "satisfactory", "verySatisfactory", "outstanding"];

    public static FormObject Sf5(int boys = 20, int girls = 26) => Object(
        ("school", Object(
            ("name", Text("Invented Academy of Halimbawa")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Division of Halimbawa")), ("region", Text("Region X")))),
        ("schoolYear", Text("2027-2028")), ("curriculum", Text("K to 12")), ("gradeLevel", Text("Grade 7")), ("section", Text("Ilang")),
        ("boys", List(Enumerable.Range(1, boys).Select(i => Learner("BATANG", i)))),
        ("girls", List(Enumerable.Range(1, girls).Select(i => Learner("DALAGANG", 500 + i)))),
        ("learnerCount", Object(("boys", Number(boys)), ("girls", Number(girls)), ("all", Number(boys + girls)))),
        ("summary", Object([.. Rows.Select((row, i) => (row, (FormData)Object(("male", Number(100 + i)), ("female", Number(200 + i)), ("total", Number(300 + i)))))])),
        ("adviser", Text("GURO A. HALIMBAWA")), ("schoolHead", Text("PUNONG B. HALIMBAWA")));

    public static FormObject Sf10Jhs(int records = 5) => Object(
        ("learner", Object(
            ("lastName", Text("HALIMBAWA")), ("firstName", Text("MARIA SUBOK")), ("nameExtension", Text("II")), ("middleName", Text("KATHA")),
            ("lrn", Text("999900000001")), ("birthDate", Date(new DateOnly(2014, 2, 3))), ("sex", Text("Female")))),
        ("elementary", Object(
            ("generalAverage", Number(88)), ("citation", Text("Sample citation")), ("schoolName", Text("Invented Elementary School")),
            ("schoolId", Text("999998")), ("schoolAddress", Text("Sample St., Halimbawa")))),
        ("otherCredential", Object(
            ("peptRating", Number(81)), ("alsRating", Number(82)), ("other", Text("Sample")),
            ("assessedOn", Date(new DateOnly(2026, 5, 6))), ("testingCentre", Text("Invented Testing Center")))),
        ("records", List(Enumerable.Range(0, records).Select(Record))),
        ("certificationOnFront", Certification(8)), ("certificationOnBack", Certification(11)));

    private static FormObject Learner(string name, int number) => Object(
        ("lrn", Text($"9999{number:00000000}")), ("name", Text($"{name}, SUBOK {number} KATHA")), ("generalAverage", Number(75 + (number % 20))),
        ("actionTaken", Text("PROMOTED")), ("areasNotMet", Text("Invented area")));

    private static FormData Record(int year) => Object(
        ("school", Object(
            ("name", Text($"Invented Academy {year}")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Halimbawa")), ("region", Text("X")))),
        ("gradeLevel", Number(7 + year)), ("section", Text("Ilang")), ("schoolYear", Text($"{2027 + year}-{2028 + year}")), ("adviser", Text("GURO A. HALIMBAWA")),
        ("areas", Object([.. Areas.Select((area, i) => (area, (FormData)Object(("final", Number(76 + year + i)), ("remarks", Text("Passed")))))])),
        ("otherAreas", List(Enumerable.Range(1, 4).Select(i => (FormData)Object(("name", Text($"Invented Language {i}")), ("final", Number(89 + i)), ("remarks", Text("Passed")))))),
        ("generalAverage", Number(80 + year)), ("generalRemarks", Text("Promoted")),
        ("remedial", Object(
            ("from", Date(new DateOnly(2028 + year, 4, 5))), ("to", Date(new DateOnly(2028 + year, 5, 6))),
            ("areas", List(Enumerable.Range(1, 2).Select(i => (FormData)Object(("name", Text($"Invented Area {i}")), ("final", Number(70 + i)), ("mark", Number(80 + i)), ("recomputed", Number(76 + i)), ("remarks", Text("Passed")))))))));

    private static FormObject Certification(int grade) => Object(
        ("learnerName", Text("MARIA SUBOK K. HALIMBAWA II")), ("lrn", Text("999900000001")), ("eligibleForGrade", Number(grade)),
        ("schoolName", Text("Invented Academy")), ("schoolId", Text("999999")), ("lastSchoolYear", Text("2027-2028")),
        ("date", Date(new DateOnly(2028, 6, 7))), ("schoolHead", Text("PUNONG B. HALIMBAWA")));
}
