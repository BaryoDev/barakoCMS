using PhSchool.Rules.Forms;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Invented people, schools and numbers for the older Senior High School forms.</summary>
internal static class SampleShsData
{
    private static readonly string[] Movements = ["droppedOut", "transferredOut", "transferredIn", "shiftedOut", "shiftedIn"];

    public static FormObject Sf1(int boys = 40, int girls = 40) => WithHeading(
        ("boys", People("BATANG", 0, boys, Enrolled)), ("girls", People("DALAGANG", 500, girls, Enrolled)),
        ("learnerCount", BySex(40)), ("registered", Object(("semesterBegins", BySex(41)), ("semesterEnds", BySex(42)))),
        ("semesterBegins", Date(new DateOnly(2027, 6, 7))), ("semesterEnds", Date(new DateOnly(2027, 10, 8))));

    public static FormObject Sf3(int boys = 40, int girls = 38, int books = 10) => WithHeading(
        ("boys", People("BATANG", 0, boys, number => Reader("BATANG", number, books), withNumber: false)),
        ("girls", People("DALAGANG", 500, girls, number => Reader("DALAGANG", number, books), withNumber: false)),
        ("books", List(Enumerable.Range(1, books).Select(i => (FormData)Object(
            ("title", Text($"Invented Book {i}")), ("issued", BySex(i)), ("returned", BySex(i + 20)))))));

    public static FormObject Sf4() => WithHeading(
        ("month", Text("August")), ("grade11", Strands(11, 100)), ("grade12", Strands(11, 200)),
        ("totals", Object(("grade11", Movement(300)), ("grade12", Movement(400)), ("all", Movement(500)))));

    public static FormObject Sf5A(int boys = 31, int girls = 22) => WithHeading(
        ("boys", People("BATANG", 0, boys, StatusOf)), ("girls", People("DALAGANG", 500, girls, StatusOf)),
        ("summary", Object(
            ("firstSemester", Object(("complete", BySex(1)), ("incomplete", BySex(2)), ("total", BySex(3)))),
            ("secondSemester", Object(("complete", BySex(4)), ("incomplete", BySex(5)), ("total", BySex(6)))),
            ("schoolYear", Object(("regular", BySex(7)), ("irregular", BySex(8)), ("total", BySex(9)))))));

    public static FormObject Sf5B(int boys = 29, int girls = 21) => WithHeading(
        ("boys", People("BATANG", 0, boys, Finished)), ("girls", People("DALAGANG", 500, girls, Finished)),
        ("summary", Object(
            ("completed", Object(("withinTwoYears", BySex(1)), ("moreThanTwoYears", BySex(2)), ("total", BySex(3)))),
            ("certificates", Object(("nc3", BySex(4)), ("nc2", BySex(5)), ("nc1", BySex(6)), ("total", BySex(7)))))));

    public static FormObject Sf6() => WithHeading(
        ("grade11", List(Enumerable.Range(1, 8).Select(i => (FormData)TrackStatus(i * 10, $"Invented Strand {i}")))),
        ("grade12", List(Enumerable.Range(1, 9).Select(i => (FormData)TrackStatus(100 + (i * 10), $"Invented Strand {i}")))),
        ("totals", Object(("grade11", TrackStatus(200)), ("grade12", TrackStatus(210)), ("all", TrackStatus(220)))));

    public static FormObject Sf7(int people = 6, int subjects = 6) => WithHeading(
        ("teachingItems", List(Enumerable.Range(1, 4).Select(i => (FormData)Object(("title", Text($"Invented Teacher {i}")), ("incumbents", Number(i)))))),
        ("nonTeachingItems", List(Enumerable.Range(1, 4).Select(i => (FormData)Object(("title", Text($"Invented Clerk {i}")), ("incumbents", Number(10 + i)))))),
        ("otherAppointments", List(Enumerable.Range(1, 4).Select(i => (FormData)Object(
            ("title", Text($"Invented Aide {i}")), ("appointment", Text("Sample")), ("fundSource", Text("Sample fund")), ("teaching", Number(i)), ("nonTeaching", Number(20 + i)))))),
        ("personnel", List(Enumerable.Range(1, people).Select(i => (FormData)Staff(i, subjects)))),
        ("updatedOn", Date(new DateOnly(2027, 8, 9))));

    public static FormObject Sf10(int semesters = 4) => Object(
        ("learner", Object(
            ("lastName", Text("HALIMBAWA")), ("firstName", Text("ANA SUBOK")), ("middleName", Text("KATHA")), ("lrn", Text("999900000003")),
            ("birthDate", Date(new DateOnly(2010, 4, 5))), ("sex", Text("FEMALE")), ("shsAdmissionDate", Date(new DateOnly(2025, 6, 7))))),
        ("eligibility", Object(
            ("highSchool", Object(("mark", Text("\u2044")), ("generalAverage", Number(88)))),
            ("juniorHighSchool", Object(("mark", Text("\u2044")), ("generalAverage", Number(89)))), ("completedOn", Date(new DateOnly(2025, 3, 4))),
            ("school", Object(("name", Text("Invented Junior High School")), ("address", Text("Halimbawa")))),
            ("pept", Object(("mark", Text("\u2044")), ("rating", Number(81)))), ("als", Object(("mark", Text("\u2044")), ("rating", Number(82)))),
            ("other", Object(("mark", Text("\u2044")), ("text", Text("Sample")))), ("assessedOn", Date(new DateOnly(2025, 2, 3))),
            ("learningCenter", Text("Invented Learning Center")))),
        ("semesters", List(Enumerable.Range(0, semesters).Select(Semester))),
        ("substitutions", Titles("Invented Substitution", 2)), ("specializedSubjects", Titles("Invented Specialized Subject", 9)), ("otherSubjects", Titles("Invented Other Subject", 3)),
        ("trackAccomplished", Text("Sample track")), ("awards", Text("Sample award")), ("graduatedOn", Date(new DateOnly(2027, 4, 5))), ("certifiedBy", Text("PUNONG B. HALIMBAWA")),
        ("certifiedOn", Date(new DateOnly(2027, 4, 6))), ("remarks", Text("Sample purpose")), ("issuedOn", Date(new DateOnly(2027, 4, 7))));

    /// <summary>For what a form has no box for, which the filler would report.</summary>
    internal static FormObject Without(this FormObject data, params string[] fields) =>
        Object([.. data.Fields.Where(field => !fields.Contains(field.Key)).Select(field => (field.Key, field.Value))]);

    private static FormObject WithHeading(params (string Name, FormData Value)[] own) => Object(
    [
        ("school", Object(
            ("name", Text("Invented Academy")), ("id", Text("999999")), ("district", Text("Sample I")), ("division", Text("Halimbawa")), ("region", Text("X")))),
        ("semester", Text("First")), ("schoolYear", Text("2027-2028")), ("gradeLevel", Text("11")), ("trackStrand", Text("Sample track")), ("section", Text("Ilang")),
        ("course", Text("Sample course")), ("adviser", Text("GURO A. HALIMBAWA")), ("schoolHead", Text("PUNONG B. HALIMBAWA")), .. own,
    ]);

    private static FormData People(string name, int after, int count, Func<int, FormData> more, bool withNumber = true) =>
        List(Enumerable.Range(after + 1, count).Select(number => (FormData)Object(
        [
            .. withNumber ? [("lrn", Text($"9999{number:00000000}"))] : Array.Empty<(string, FormData)>(), ("name", Text($"{name}, SUBOK {number} K.")), .. ((FormObject)more(number)).Fields.Select(field => (field.Key, field.Value)),
        ])));

    private static FormData Enrolled(int number) => Object(
        ("sex", Text(number > 500 ? "F" : "M")), ("birthDate", Date(new DateOnly(2010, 1, 1).AddDays(number))), ("age", Number(16)), ("religion", Text("Sample")),
        ("address", Object(("street", Text("Purok 1")), ("barangay", Text("Halimbawa")), ("municipality", Text("Sample Town")), ("province", Text("Halimbawa")))),
        ("father", Text("AMA B. HALIMB")), ("mother", Text("INA K. HALIMB")), ("guardian", Object(("name", Text("LOLA B. HALIMB")), ("relationship", Text("Lola")))),
        ("contactNumber", Text("0999 000 0000")), ("remarks", Text("Sample")));

    private static FormData Reader(string name, int number, int books) => Object(
        ("books", List(Enumerable.Range(0, books).Select(i => (FormData)Object(
            ("issued", Date(new DateOnly(2027, 6, 7 + i))), ("returned", i == 9 ? Text("FM") : Date(new DateOnly(2027, 10, 7 + i))))))),
        ("remarks", Text($"Sample {name[0]}{number}")));

    private static FormData StatusOf(int number) => Object(
        ("backSubjects", Text($"Invented Subject {number}")), ("semesterStatus", Text("COMPLETE")), ("schoolYearStatus", Text("REGULAR")));

    private static FormData Finished(int number) => Object(("completedInTwoYears", Text("Y")), ("nationalCertificate", Text($"NC II {number}")));

    private static FormData Strands(int count, int first) =>
        List(Enumerable.Range(0, count).Select(i => (FormData)Object([("track", Text("Sample")), ("strand", Text($"Strand {i + 1}")), .. Movement(first + i).Fields.Select(field => (field.Key, field.Value))])));

    private static FormObject Movement(int first) => Object(
    [
        ("registered", BySex(first)), ("attendance", Object(("dailyAverage", BySex(30)), ("percent", BySex(30)))),
        .. Movements.Select((kind, i) => (kind, (FormData)Object(("before", BySex(i)), ("month", BySex(i + 1)), ("toDate", BySex(i + 2))))),
    ]);

    private static FormObject TrackStatus(int first, string? track = null) => Object(
        ("track", Text(track ?? "")), ("semester", Object(("complete", BySex(first)), ("incomplete", BySex(first + 1)), ("total", BySex(first + 2)))),
        ("schoolYear", Object(("regular", BySex(first + 3)), ("irregular", BySex(first + 4)), ("total", BySex(first + 5)))));

    private static FormObject Staff(int number, int subjects) => Object(
        ("employeeNumber", Text($"E-{number:000}")), ("name", Text($"GURO {number} SUBOK HALIMBAWA")), ("sex", Text("F")), ("fundSource", Text("Sample fund")),
        ("position", Text("Invented Teacher")), ("appointment", Text("Sample")), ("degree", Text("Invented Degree")), ("major", Text("Sample major")), ("minor", Text("Sample")), ("remarks", Text("Sample")),
        ("firstSemester", List(Enumerable.Range(1, subjects).Select(i => Load(i, $"Invented Subject {i}")))),
        ("secondSemester", List(Enumerable.Range(11, subjects).Select(i => Load(i, $"Invented Subject {i}")))),
        ("advisory", Load(21, "")), ("ancillary", Load(22, "")), ("averageMinutesPerDay", Number(300 + number)));

    private static FormData Load(int number, string subject) => Object(
        ("subject", Text(subject)), ("sections", Text("11 Ilang")), ("days", Text("MWF")), ("from", Text("7:30")), ("to", Text("8:30")), ("minutesPerWeek", Number(200 + number)));

    private static FormData Semester(int item) => Object(
        ("school", Object(("name", Text($"Invented Academy {item}")), ("id", Text("999999")))), ("gradeLevel", Number(11 + (item / 2))), ("schoolYear", Text($"{2025 + (item / 2)}-{2026 + (item / 2)}")),
        ("semester", Text(item % 2 == 0 ? "1ST" : "2ND")), ("trackStrand", Text("Sample track")), ("section", Text("Ilang")),
        ("subjects", List(Enumerable.Range(1, 12).Select(i => (FormData)Object(("kind", Text("Core")), ("name", Text($"Invented Subject {(20 * item) + i}")))))),
        ("remarks", Text("Sample remark")), ("adviser", Text("GURO A. HALIMBAWA")), ("authorizedPerson", Text("TALA D. HALIMBAWA")), ("checkedOn", Date(new DateOnly(2026, 5, 6))),
        ("remedial", Object(
            ("from", Date(new DateOnly(2026, 5, 7))), ("to", Date(new DateOnly(2026, 5, 28))), ("school", Object(("name", Text("Invented Academy")), ("id", Text("999999")))), ("teacher", Text("GURO E. HALIMBAWA")),
            ("subjects", List(Enumerable.Range(1, 4).Select(i => (FormData)Object(
                ("kind", Text("Core")), ("name", Text($"Invented Subject {i}")), ("failedFinal", Number(70 + i)), ("mark", Number(80 + i)))))))));

    private static FormData Titles(string title, int count) => List(Enumerable.Range(1, count).Select(i => Text($"{title} {i}")));

    private static FormData BySex(int first) =>
        Object(("male", Number(first)), ("female", Number(first + 1)), ("total", Number(first + 2)));
}
