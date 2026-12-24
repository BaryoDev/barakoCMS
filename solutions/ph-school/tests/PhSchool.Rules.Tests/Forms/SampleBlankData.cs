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

    private static readonly string[] HealthColumns =
    [
        "severelyWasted", "wasted", "normal", "overweight", "obese", "bmiTotal",
        "severelyStunted", "stunted", "normalHeight", "tall", "heightTotal",
    ];

    private static readonly string[] ElementaryAreas =
    [
        "motherTongue", "filipino", "english", "mathematics", "science", "aralingPanlipunan", "eppTle", "mapeh", "music", "arts",
        "physicalEducation", "health", "edukasyonSaPagpapakatao", "arabicLanguage", "islamicValuesEducation",
    ];

    private static readonly string[] MonthRows =
    [
        "enrolment", "lateEnrolment", "registered", "percentOfEnrolment", "averageDailyAttendance", "percentOfAttendance",
        "absentFiveDays", "noLongerInSchool", "transferredOut", "transferredIn", "shiftedOut", "shiftedIn",
    ];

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

    public static FormObject Sf10Elementary(int records = 8) => Object(
        ("learner", Object(
            ("lastName", Text("HALIMBAWA")), ("firstName", Text("PEDRO SUBOK")), ("nameExtension", Text("III")), ("middleName", Text("KATHA")),
            ("lrn", Text("999900000002")), ("birthDate", Date(new DateOnly(2018, 3, 4))), ("sex", Text("Male")))),
        ("kindergarten", Object(("schoolName", Text("Invented Kindergarten")), ("schoolId", Text("999997")), ("schoolAddress", Text("Sample St., Halimbawa")))),
        ("otherCredential", Object(
            ("peptRating", Number(81)), ("assessedOn", Date(new DateOnly(2026, 5, 6))), ("other", Text("Sample")),
            ("testingCentre", Text("Invented Testing Center, Halimbawa")), ("remark", Text("Sample remark")))),
        ("records", List(Enumerable.Range(0, records).Select(ElementaryRecord))),
        ("certifications", List(Enumerable.Range(1, 3).Select(i => (FormData)Object(
            ("learnerName", Text("PEDRO SUBOK K. HALIMBAWA III")), ("lrn", Text("999900000002")), ("eligibleForGrade", Number(i)),
            ("schoolName", Text("Invented Academy")), ("schoolId", Text("999999")), ("schoolDivision", Text("Halimbawa")), ("lastSchoolYear", Text("2027-2028")),
            ("date", Date(new DateOnly(2028, 6, 7))), ("schoolHead", Text("PUNONG B. HALIMBAWA")))))));

    public static FormObject Sf6() => Object(
        ("school", Object(
            ("name", Text("Invented Academy of Halimbawa")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Halimbawa")), ("region", Text("Region X")), ("totals", Totals(700)))),
        ("schoolYear", Text("2027-2028")), ("schoolHead", Text("PUNONG B. HALIMBAWA")),
        ("grades", List(Enumerable.Range(1, 6).Select(grade => (FormData)Totals(100 * grade)))));

    public static FormObject Sf5Kinder(int boys = 28, int girls = 23) => Object(
        ("school", Object(
            ("name", Text("Invented Academy")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Halimbawa")), ("region", Text("Region X")))),
        ("schoolYear", Text("2027-2028")), ("section", Text("Ilang")),
        ("boys", List(Enumerable.Range(1, boys).Select(i => Kinder("BATANG", i, i)))),
        ("girls", List(Enumerable.Range(1, girls).Select(i => Kinder("DALAGANG", 500 + i, i)))),
        ("learnerCount", Object(("boys", Number(boys)), ("girls", Number(girls)), ("all", Number(boys + girls)))),
        ("summary", Object([.. new[] { "ready", "needsIntervention", "highlyAdvanced", "slightlyAdvanced", "average", "slightDelay", "significantDelay", "all" }
            .Select((row, i) => (row, (FormData)(row == "all" ? BySex(10 + i).Without("total") : BySex(10 + i))))])),
        ("adviser", Text("GURO A. HALIMBAWA")), ("schoolHead", Text("PUNONG B. HALIMBAWA")));

    public static FormObject Sf8(int boys = 45, int girls = 44) => Object(
        ("school", Object(
            ("name", Text("Invented Academy")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Halimbawa")), ("region", Text("Region X")))),
        ("gradeLevel", Number(7)), ("section", Text("Ilang")), ("trackStrand", Text("Sample")), ("schoolYear", Text("2027-2028")),
        ("boys", List(Enumerable.Range(1, boys).Select(i => Measured("BATANG", i)))),
        ("girls", List(Enumerable.Range(1, girls).Select(i => Measured("DALAGANG", 500 + i)))),
        ("summary", Object([.. new[] { "male", "female", "total" }.Select((row, i) => (row, (FormData)Object([.. HealthColumns.Select((column, j) => (column, (FormData)Number((20 * i) + j)))])))])),
        ("assessedOn", Date(new DateOnly(2027, 8, 9))), ("assessedBy", Text("GURO A. HALIMBAWA")), ("certifiedBy", Text("PUNONG B. HALIMBAWA")),
        ("reviewedBy", Text("SURI C. HALIMBAWA")));

    public static FormObject Sf10StrengthenedShs(int semesters = 4) => Object(
        ("learner", Object(
            ("lastName", Text("HALIMBAWA")), ("firstName", Text("ANA SUBOK")), ("nameExtension", Text("II")), ("middleName", Text("KATHA")), ("lrn", Text("999900000003")),
            ("birthDate", Date(new DateOnly(2011, 4, 5))), ("sex", Text("FEMALE")), ("shsAdmissionDate", Date(new DateOnly(2027, 6, 7))))),
        ("eligibility", Object(
            ("highSchool", Object(("generalAverage", Number(88)))), ("juniorHighSchool", Object(("generalAverage", Number(89)))), ("completedOn", Date(new DateOnly(2027, 3, 4))),
            ("school", Object(("name", Text("Invented Junior High School")), ("address", Text("Halimbawa")))), ("peptRating", Number(81)), ("alsRating", Number(82)),
            ("other", Text("Sample")), ("assessedOn", Date(new DateOnly(2027, 2, 3))), ("learningCenter", Text("Invented Learning Center")))),
        ("semesters", List(Enumerable.Range(0, semesters).Select(Semester))),
        ("academicElectives", List(Enumerable.Range(1, 15).Select(i => Text($"Invented Academic Elective {i}")))),
        ("techProElectives", List(Enumerable.Range(1, 15).Select(i => Text($"Invented TechPro Elective {i}")))),
        ("otherSubjects", List(Enumerable.Range(1, 10).Select(i => (FormData)Object(("track", Text("ACADEMIC")), ("subject", Text($"Invented Subject {i}")), ("quarters", Number(2)))))),
        ("trackAccomplished", Text("ACADEMIC")), ("awards", Text("Sample award")), ("graduatedOn", Date(new DateOnly(2029, 4, 5))), ("confirmedBy", Text("PUNONG B. HALIMBAWA")),
        ("confirmedOn", Date(new DateOnly(2029, 4, 6))), ("remarks", Text("Sample purpose")), ("issuedOn", Date(new DateOnly(2029, 4, 7))));

    public static FormObject Sf2Shs(int boys = 17, int girls = 27) => Object(
        ("school", Object(
            ("name", Text("Invented Academy")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Halimbawa")), ("region", Text("Region X")))),
        ("semester", Text("First")), ("schoolYear", Text("2027-2028")), ("gradeLevel", Text("11")), ("trackStrand", Text("Sample track")), ("section", Text("Ilang")),
        ("course", Text("Sample course")), ("month", Text("August")), ("schoolDays", Number(21)),
        ("dates", List(Enumerable.Range(1, 30).Select(day => FormData.Number(day)))),
        ("boys", List(Enumerable.Range(1, boys).Select(i => Attendance("BATANG", i)))),
        ("girls", List(Enumerable.Range(1, girls).Select(i => Attendance("DALAGANG", 500 + i)))),
        ("daily", List(Enumerable.Range(0, 30).Select(day => (FormData)Object(("male", Number(day)), ("female", Number(day + 30)), ("total", Number(day + 60)))))),
        ("totals", Object(("absent", BySex(1)), ("tardy", BySex(2)))),
        ("summary", Object([.. MonthRows.Select((row, i) => (row, (FormData)BySex(10 + i)))])),
        ("adviser", Text("GURO A. HALIMBAWA")), ("schoolHead", Text("PUNONG B. HALIMBAWA")));

    private static FormData Semester(int item) => Object(
        ("school", Object(("name", Text($"Invented Academy {item}")), ("id", Text("999999")))), ("section", Text("Ilang")), ("track", Text("ACADEMIC")),
        ("schoolYear", Text($"{2027 + (item / 2)}-{2028 + (item / 2)}")),
        ("electives", List(Enumerable.Range(1, item < 2 ? 7 : 10).Select(i => (FormData)Object(("track", Text("ACADEMIC")), ("subject", Text($"Invented Elective {(10 * item) + i}")))))),
        ("remarks", Text("Sample remark")), ("adviser", Text("GURO A. HALIMBAWA")), ("authorizedPerson", Text("TALA D. HALIMBAWA")), ("checkedOn", Date(new DateOnly(2028, 5, 6))),
        ("remediation", Object(
            ("from", Date(new DateOnly(2028, 5, 7))), ("to", Date(new DateOnly(2028, 5, 28))), ("school", Object(("name", Text("Invented Academy")), ("id", Text("999999")))),
            ("teacher", Text("GURO E. HALIMBAWA")),
            ("subjects", List(Enumerable.Range(1, 4).Select(i => (FormData)Object(
                ("track", Text("CORE")), ("subject", Text($"Invented Subject {i}")), ("failedFinal", Number(70 + i)), ("mark", Number(80 + i)), ("remark", Text("Sample")))))))));

    private static FormObject Attendance(string name, int number) => Object(
        ("name", Text($"{name}, SUBOK {number} KATHA")), ("days", List(Enumerable.Range(0, 30).Select(_ => Text("x")))), ("absent", Number(30)), ("tardy", Number(0)), ("remarks", Text("Sample")));

    private static FormObject BySex(int first) => Object(("male", Number(first)), ("female", Number(first + 1000)), ("total", Number(first + 2000)));

    private static FormObject Totals(int first) => Object([.. Rows.Append("total").Select((row, i) => (row, (FormData)BySex(first + i)))]);

    private static FormObject Kinder(string name, int number, int row) => Object(
        ("number", Number(row)), ("lrn", Text($"9999{number:00000000}")), ("name", Text($"{name}, SUBOK {number} KATHA")), ("standardScore", Number(80 + row)),
        ("interpretation", Text("Average")), ("appraisal", Text("Grade One Ready")));

    private static FormObject Measured(string name, int number) => Object(
        ("lrn", Text($"9999{number:00000000}")), ("name", Text($"{name}, SUBOK {number}")), ("birthDate", Date(new DateOnly(2014, 1, 1).AddDays(number))),
        ("age", Number(13)), ("weightKg", Number(40.5m + number)), ("heightM", Number(1.45m)), ("heightSquared", Number(2.1m)), ("bmi", Number(19.5m)),
        ("bmiCategory", Text("Normal")), ("heightForAge", Text("Normal")), ("remarks", Text("Sample")));

    private static FormData ElementaryRecord(int year) => Object(
        ("school", Object(
            ("name", Text($"Invented Academy {year}")), ("id", Text("999999")), ("district", Text("Sample I")),
            ("division", Text("Halimbawa")), ("region", Text("X")))),
        ("gradeLevel", Number(1 + year)), ("section", Text("Ilang")), ("schoolYear", Text($"{2027 + year}-{2028 + year}")), ("adviser", Text("GURO A. HALIMBAWA")),
        ("areas", Object([.. ElementaryAreas.Select((area, i) => (area, (FormData)Object(("final", Number(75 + year + i)), ("remarks", Text("Passed")))))])),
        ("generalAverage", Number(80 + year)), ("generalRemarks", Text("Promoted")),
        ("remedial", Remedial(year)));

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
        ("remedial", Remedial(year)));

    private static FormObject Remedial(int year) => Object(
        ("from", Date(new DateOnly(2028 + year, 4, 5))), ("to", Date(new DateOnly(2028 + year, 5, 6))),
        ("areas", List(Enumerable.Range(1, 2).Select(i => (FormData)Object(
            ("name", Text($"Invented Area {i}")), ("final", Number(70 + i)), ("mark", Number(80 + i)), ("recomputed", Number(76 + i)), ("remarks", Text("Passed")))))));

    private static FormObject Certification(int grade) => Object(
        ("learnerName", Text("MARIA SUBOK K. HALIMBAWA II")), ("lrn", Text("999900000001")), ("eligibleForGrade", Number(grade)),
        ("schoolName", Text("Invented Academy")), ("schoolId", Text("999999")), ("lastSchoolYear", Text("2027-2028")),
        ("date", Date(new DateOnly(2028, 6, 7))), ("schoolHead", Text("PUNONG B. HALIMBAWA")));
}
