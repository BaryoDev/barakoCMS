using PhSchool.Rules.Forms;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Invented people, schools and numbers for the school's own layouts, Kindergarten to Grade 10.</summary>
internal static class SampleSchoolData
{
    public static FormObject Sf1(int boys = 8, int girls = 8) => WithHeading(
        ("gradeLevel", Text("Grade 7")), ("section", Text("Ilang-Ilang")), ("adviser", Text("GURO A. HALIMBAWA")),
        ("boys", People("BATANG", 0, boys, Enrolled)), ("girls", People("DALAGANG", 500, girls, Enrolled)), ("learnerCount", BySex(40)),
        ("registered", Object(("schoolYearBegins", BySex(41)), ("schoolYearEnds", BySex(42)))),
        ("schoolYearBegins", Date(new DateOnly(2027, 6, 7))), ("schoolYearEnds", Date(new DateOnly(2028, 3, 31))));

    public static FormObject Sf2(int boys = 17, int girls = 17) => WithHeading(
        ("gradeLevel", Text("Grade 7")), ("section", Text("Ilang-Ilang")), ("month", Text("September 2027")), ("schoolDays", Number(21)),
        ("adviser", Text("GURO A. HALIMBAWA")), ("schoolHead", Text("PUNONG B. HALIMBAWA")),
        ("dates", List(Enumerable.Range(1, 25).Select(day => Number(day)))),
        ("boys", People("BATANG", 0, boys, Present, withNumber: false)), ("girls", People("DALAGANG", 500, girls, Present, withNumber: false)),
        ("daily", List(Enumerable.Range(0, 25).Select(day => (FormData)BySex(20 + day)))),
        ("totals", Object(("absent", BySex(101)), ("tardy", BySex(102)))),
        ("summary", Object([.. MonthRows.Select((row, i) => (row, (FormData)BySex(10 + i)))])));

    public static FormObject Sf3(int boys = 11, int girls = 11) => WithHeading(
        ("gradeLevel", Text("Grade 7")), ("section", Text("Ilang-Ilang")), ("adviser", Text("GURO A. HALIMBAWA")),
        ("boys", People("BATANG", 0, boys, Reader, withNumber: false)), ("girls", People("DALAGANG", 500, girls, Reader, withNumber: false)),
        ("books", List(Enumerable.Range(1, 10).Select(i => (FormData)Object(("title", Text($"Invented Book of Sample {i}")), ("issued", BySex(i)), ("returned", BySex(i + 20)))))));

    public static FormObject Sf4(int sections = 26) => WithHeading(
        ("month", Text("September 2027")), ("schoolHead", Text("PUNONG B. HALIMBAWA")),
        ("sections", List(Enumerable.Range(1, sections).Select(i => (FormData)Object(
            [("gradeLevel", Text($"Grade {(i + 1) / 2}")), ("section", Text($"Sample {i}")), ("adviser", Text($"GURO {i} HALIMBAWA")), .. Movement(i).Fields.Select(field => (field.Key, field.Value))])))),
        ("gradeLevels", List(Enumerable.Range(0, 11).Select(i => (FormData)Object(
            [("gradeLevel", Text(i == 0 ? "Kindergarten" : $"Grade {i}")), .. Movement(100 + i).Fields.Select(field => (field.Key, field.Value))])))),
        ("totals", Object(("all", Movement(900)))));

    public static FormObject Sf7(int people = 4) => WithHeading(
        ("schoolHead", Text("PUNONG B. HALIMBAWA")), ("updatedOn", Date(new DateOnly(2027, 8, 9))),
        ("teachingItems", List(Enumerable.Range(1, 20).Select(i => (FormData)Object(("title", Text($"Invented Teacher {i}")), ("incumbents", Number(i)))))),
        ("nonTeachingItems", List(Enumerable.Range(1, 20).Select(i => (FormData)Object(("title", Text($"Invented Clerk {i}")), ("incumbents", Number(30 + i)))))),
        ("otherAppointments", List(Enumerable.Range(1, 20).Select(i => (FormData)Object(
            ("title", Text($"Invented Aide {i}")), ("appointment", Text("Sample contract")), ("fundSource", Text("Sample fund")), ("teaching", Number(i)), ("nonTeaching", Number(20 + i)))))),
        ("personnel", List(Enumerable.Range(1, people).Select(i => (FormData)Staff(i)))));

    public static FormObject LisRegistry(int learners = 40) => Object(
        ("school", Object(("name", Text("Invented Academy")), ("id", Text("999999")), ("division", Text("Halimbawa City")), ("region", Text("Region X")))),
        ("learners", List(Enumerable.Range(1, learners).Select(i => (FormData)Object(
            ("lrn", Text($"9999{i:00000000}")), ("lastName", Text($"HALIMBAWA {i}")), ("firstName", Text("ANA SUBOK")), ("middleName", Text("KATHANG")), ("nameExtension", Text("JR")),
            ("sex", Text(i % 2 == 0 ? "M" : "F")), ("birthDate", Date(new DateOnly(2014, 1, 1).AddDays(i))), ("gradeLevel", Text("Grade 7")), ("section", Text("Ilang-Ilang")), ("firstAttendance", Date(new DateOnly(2027, 6, 7))),
            ("address", Object(("province", Text("Lalawigan")), ("municipality", Text("Sample Town")), ("barangay", Text("Halimbawa")))),
            ("guardian", Object(("name", Text("LOLA B. SUBOK")), ("relationship", Text("RELATIVE")))), ("gastpe", Text("N")))))));

    private static readonly string[] MonthRows =
        ["enrolment", "lateEnrolment", "registered", "percentOfEnrolment", "averageDailyAttendance", "percentOfAttendance", "absentFiveDays", "noLongerInSchool", "transferredOut", "transferredIn"];

    private static FormObject Present(int number) => Object(
        ("days", List(Enumerable.Range(0, 25).Select(day => (day + number) % 6 == 0 ? Text("x") : (day + number) % 11 == 0 ? Text("N") : Blank))), ("absent", Number(number % 9)), ("tardy", Number(number % 7)), ("remarks", Text($"T/I Invented School {number}")));

    private static FormObject Reader(int number) => Object(
        ("books", List(Enumerable.Range(0, 10).Select(i => (FormData)Object(("issued", Date(new DateOnly(2027, 6, 7 + i))), ("returned", i == 9 ? Text("FM") : Date(new DateOnly(2028, 3, 7 + i))))))), ("remarks", Text("LLTR")));

    private static FormObject Movement(int first) => Object(
    [
        ("registered", BySex(first)), ("attendance", Object(("dailyAverage", Part(28.55m)), ("percent", Part(95.25m)))),
        .. new[] { "droppedOut", "transferredOut", "transferredIn", "mortality" }.Select((kind, i) => (kind, (FormData)Object(("before", BySex(i)), ("month", BySex(i + 1)), ("toDate", BySex(i + 2))))),
    ]);

    private static FormObject Part(decimal value) => Object(("male", Number(value)), ("female", Number(value + 1)), ("total", Number(value + 0.5m)));

    private static FormObject Staff(int number) => Object(
        ("employeeNumber", Text($"E-{number:000}")), ("name", Text($"GURO {number} SUBOK HALIMBAWA")), ("sex", Text("F")), ("fundSource", Text("Sample fund")), ("position", Text("Invented Teacher")),
        ("appointment", Text("Regular")), ("degree", Text("Invented Degree")), ("major", Text("Sample major")), ("minor", Text("Sample minor")), ("remarks", Text("Sample remark")),
        ("assignments", List(Enumerable.Range(1, 6).Select(i => (FormData)Load(i, $"Invented Subject {i}")))),
        ("advisory", Load(21, null)), ("ancillary", Load(22, null)), ("averageMinutesPerDay", Number(300 + number)));

    private static FormObject Load(int number, string? subject) => Object(
    [
        .. subject is null ? Array.Empty<(string, FormData)>() : [("subject", Text(subject))],
        ("sections", Text("7 Ilang-Ilang")), ("days", Text("MTWTHF")), ("from", Text("7:30")), ("to", Text("8:30")), ("minutesPerWeek", Number(200 + number)),
    ]);

    private static FormObject WithHeading(params (string Name, FormData Value)[] own) => Object(
    [
        ("school", Object(
            ("name", Text("Invented Academy of Halimbawa")), ("id", Text("999999")), ("district", Text("Sample District I")), ("division", Text("Halimbawa City")), ("region", Text("Region X")))),
        ("schoolYear", Text("2027-2028")), .. own,
    ]);

    private static FormData People(string name, int after, int count, Func<int, FormObject> more, bool withNumber = true) =>
        List(Enumerable.Range(after + 1, count).Select(number => (FormData)Object(
            [.. withNumber ? [("lrn", Text($"9999{number:00000000}"))] : Array.Empty<(string, FormData)>(), ("name", Text($"{name}, SUBOK {number} KATHANG")), .. more(number).Fields.Select(field => (field.Key, field.Value))])));

    private static FormObject Enrolled(int number) => Object(
        ("sex", Text(number > 500 ? "F" : "M")), ("birthDate", Date(new DateOnly(2014, 1, 1).AddDays(number))), ("age", Number(13)),
        ("motherTongue", Text("Tagalog")), ("ethnicGroup", Text("Sample group")), ("religion", Text("Sample religion")),
        ("address", Object(("street", Text("123 Kalye Halimbawa, Purok 1")), ("barangay", Text("Barangay Halimbawa")), ("municipality", Text("Sample Town")), ("province", Text("Lalawigan")))),
        ("father", Text("HALIMBAWA, AMA B.")), ("mother", Text("KATHANG, INA K.")), ("guardian", Object(("name", Text("SUBOK, LOLA B.")), ("relationship", Text("Grandmother")))),
        ("contactNumber", Text("0999 000 0000")), ("learningModality", Text("Face to face")), ("remarks", Text("T/I Invented School, 08/09/2027")));

    private static FormObject BySex(int first) => Object(("male", Number(first)), ("female", Number(first + 1)), ("total", Number(first + 2)));
}
