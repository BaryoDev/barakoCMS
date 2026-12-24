using System.Globalization;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>The made-up class in the shape each of the school's own layouts asks for.</summary>
internal static class SchoolFormValues
{
    private const int DayColumns = 25;
    private const int BookColumns = 10;
    private const int SubjectLines = 6;

    private static readonly DateOnly BooksGivenOn = new(2027, 6, 14);
    private static readonly string[] BookTitles = ["Mathematics 7 (made up)", "Science 7 (made up)", "English 7 (made up)"];

    /// <summary>Made up, like the names of the learners.</summary>
    private static readonly (string Number, string Name, string Sex, string Subject, string From, string To)[] Staff =
    [
        ("T-01", "Pisara, Clarita Yeso", "F", "Mathematics", "7:30", "8:30"),
        ("T-02", "Pambura, Renato Lapis", "M", "Science", "8:30", "9:30"),
        ("T-03", "Tisa, Lorna Papel", "F", "English", "10:00", "11:00"),
    ];

    public static FormValues Register(DemoState state, string month)
    {
        DateOnly begins = state.Days[0].Date;
        DateOnly ends = state.Policy.Enrolment.Dates!.LastDay;
        DateOnly ageOn = new(state.Section.SchoolYear.StartYear, 10, 31);
        (Learner Learner, DateOnly FirstDay)[] listed = [.. AttendanceMonths.Register(state)];
        FormData Line(Learner learner) => FormData.Object(
        [
            ("lrn", FormData.Text(learner.Lrn)),
            ("name", FormData.Text(BlankValues.FullName(learner))),
            ("sex", FormData.Text(learner.Sex == Sex.Male ? "M" : "F")),
            ("birthDate", FormData.Date(learner.BirthDate)),
            ("age", FormData.Number(Age.On(learner.BirthDate, ageOn).Years)),
            .. Blanks("motherTongue", "ethnicGroup", "religion", "address", "father", "mother", "guardian", "contactNumber", "learningModality", "remarks"),
        ]);
        FormObject data = OfTheClass(state,
            ("boys", Lines(listed, Sex.Male, Line)),
            ("girls", Lines(listed, Sex.Female, Line)),
            ("learnerCount", Count(listed, _ => true)),
            ("registered", FormData.Object(
                ("schoolYearBegins", Count(listed, x => x.FirstDay <= begins)),
                ("schoolYearEnds", state.Today >= ends ? Count(listed, _ => true) : FormData.Blank))),
            ("schoolYearBegins", FormData.Date(begins)),
            ("schoolYearEnds", FormData.Date(ends)));
        return new FormValues(data, ["The first and last day of the school year are made up.", .. BlankValues.NoLrn(listed.Select(x => x.Learner))]);
    }

    public static FormValues Attendance(DemoState state, string month)
    {
        CountedMonth counted = AttendanceMonths.Count(state, month);
        DateOnly[] calendar = Calendar(counted.First);
        Dictionary<DateOnly, DayAttendance> days = counted.Attendance.Days.ToDictionary(day => day.Date);
        FormData Line(Learner learner)
        {
            LearnerAttendance own = counted.Attendance.Learners.First(l => l.LearnerId == learner.Id);
            RegisteredLearner registered = counted.Registered.First(l => l.LearnerId == learner.Id);
            return FormData.Object(
                ("name", FormData.Text(BlankValues.FullName(learner))),
                ("days", FormData.List(calendar.Select(date => FormData.Text(days.ContainsKey(date) ? AttendanceCodes.For(registered, date) : null)))),
                ("absent", FormData.Number(own.DaysAbsent)),
                ("tardy", FormData.Number(own.DaysTardy)),
                ("remarks", FormData.Blank));
        }

        FormObject data = OfTheClass(state,
            ("month", FormData.Text(Say.Month(counted.First))),
            ("schoolDays", FormData.Number(counted.Attendance.SchoolDays)),
            ("dates", FormData.List(calendar.Select(date => date.Month == counted.First.Month ? FormData.Number(date.Day) : FormData.Blank))),
            ("boys", Lines(counted.Register, Sex.Male, Line)),
            ("girls", Lines(counted.Register, Sex.Female, Line)),
            ("daily", FormData.List(calendar.Select(date => days.TryGetValue(date, out DayAttendance? day) ? BySex(day.Attendance.Male, day.Attendance.Female) : FormData.Blank))),
            ("totals", FormData.Object(("absent", Total(counted, l => l.DaysAbsent)), ("tardy", Total(counted, l => l.DaysTardy)))),
            ("summary", Summary(state, counted)));
        return new FormValues(data, [.. AboutTheMonth(state, counted), "Averages and percentages are rounded to two decimals. We do not know how DepEd rounds them."]);
    }

    public static FormValues Books(DemoState state, string month)
    {
        (Learner Learner, DateOnly FirstDay)[] listed = [.. AttendanceMonths.Register(state)];
        bool HasBooks((Learner Learner, DateOnly FirstDay) learner) => learner.FirstDay <= BooksGivenOn;
        FormData Line(Learner learner) => FormData.Object(
            ("name", FormData.Text(BlankValues.FullName(learner))),
            ("books", Columns(_ => FormData.Object(
                ("issued", FormData.Date(HasBooks(listed.First(x => x.Learner.Id == learner.Id)) ? BooksGivenOn : null)),
                ("returned", FormData.Blank)))),
            ("remarks", FormData.Blank));
        FormObject data = OfTheClass(state,
            ("boys", Lines(listed, Sex.Male, Line)),
            ("girls", Lines(listed, Sex.Female, Line)),
            ("books", Columns(i => FormData.Object(("title", FormData.Text(BookTitles[i])), ("issued", Count(listed, HasBooks)), ("returned", BySex(0, 0))))));
        return new FormValues(data,
        [
            "The books and the day they were given out are made up.",
            .. listed.Where(x => !HasBooks(x)).Select(x => $"{PersonNames.Display(x.Learner)} enrolled after that day and has no books yet."),
        ]);

        static FormData Columns(Func<int, FormData> column) =>
            FormData.List(Enumerable.Range(0, BookColumns).Select(i => i < BookTitles.Length ? column(i) : FormData.Blank));
    }

    public static FormValues Movement(DemoState state, string month)
    {
        CountedMonth counted = AttendanceMonths.Count(state, month);
        FormData nobody = FormData.Object(("before", BySex(0, 0)), ("month", BySex(0, 0)), ("toDate", BySex(0, 0)));
        (string, FormData)[] counts =
        [
            ("registered", BySex(counted.Attendance.RegisteredAtEndOfMonth.Male, counted.Attendance.RegisteredAtEndOfMonth.Female)),
            ("attendance", FormData.Object(("dailyAverage", Average(counted)), ("percent", PercentPresent(counted)))),
            ("droppedOut", nobody), ("transferredOut", nobody), ("transferredIn", FormData.Blank), ("mortality", nobody),
        ];
        FormData grade = FormData.Text(state.Section.GradeLevel.ToString());
        FormObject data = OfTheSchool(state,
            ("month", FormData.Text(Say.Month(counted.First))),
            ("sections", FormData.List(
                [FormData.Object([("gradeLevel", grade), ("section", FormData.Text(state.Section.Name)), ("adviser", FormData.Text(state.Section.AdviserName)), .. counts])])),
            ("gradeLevels", FormData.List([FormData.Object([("gradeLevel", grade), .. counts])])),
            ("totals", FormData.Object(("all", FormData.Object(counts)))));
        return new FormValues(data, [.. AboutTheMonth(state, counted), "Nobody has left this made-up class, so those counts are zero."]);
    }

    public static FormValues Personnel(DemoState state, string month)
    {
        FormData section = FormData.Text($"{state.Section.GradeLevel.Value} {state.Section.Name}");
        IEnumerable<FormData> people = Staff.Select((teacher, i) => (FormData)FormData.Object(
        [
            ("employeeNumber", FormData.Text(teacher.Number)),
            ("name", FormData.Text(teacher.Name)),
            ("sex", FormData.Text(teacher.Sex)),
            ("position", FormData.Text("Teacher")),
            ("assignments", FormData.List(
                FormData.Object(
                    ("subject", FormData.Text(teacher.Subject)), ("sections", section), ("days", FormData.Text("MTWTHF")),
                    ("from", FormData.Text(teacher.From)), ("to", FormData.Text(teacher.To)), ("minutesPerWeek", FormData.Number(300)))
                .FollowedByBlanks(SubjectLines - 1))),
            ("advisory", i == 0 ? FormData.Object([("sections", section), .. Blanks("days", "from", "to", "minutesPerWeek")]) : FormData.Blank),
            ("averageMinutesPerDay", FormData.Number(60)),
            .. Blanks("fundSource", "appointment", "degree", "major", "minor", "ancillary", "remarks"),
        ]));
        FormData own = FormData.Object(
            [("title", FormData.Text("Teacher")), ("fundSource", FormData.Text("School funds")), ("teaching", FormData.Number(Staff.Length)), .. Blanks("appointment", "nonTeaching")]);
        const int positionLines = 20;
        FormObject data = OfTheSchool(state,
            ("teachingItems", FormData.List(Enumerable.Repeat(FormData.Blank, positionLines))),
            ("nonTeachingItems", FormData.List(Enumerable.Repeat(FormData.Blank, positionLines))),
            ("otherAppointments", FormData.List(own.FollowedByBlanks(positionLines - 1))),
            ("personnel", FormData.List(people)),
            ("updatedOn", FormData.Date(state.Today)));
        return new FormValues(data, ["The three teachers, their subjects and their hours are made up.", "This form is about staff. Never write a tax number on it."]);
    }

    private static FormObject OfTheClass(DemoState state, params (string, FormData)[] own) => OfTheSchool(state,
    [
        ("gradeLevel", FormData.Text(state.Section.GradeLevel.ToString())),
        ("section", FormData.Text(state.Section.Name)),
        ("adviser", FormData.Text(state.Section.AdviserName)),
        .. own,
    ]);

    private static FormObject OfTheSchool(DemoState state, params (string, FormData)[] own) => FormData.Object(
    [
        ("school", BlankValues.School(state)),
        ("schoolYear", FormData.Text(BlankValues.Year(state))),
        ("schoolHead", FormData.Blank),
        .. own,
    ]);

    /// <summary>Five weeks from Monday to Friday hold every weekday of any month.</summary>
    private static DateOnly[] Calendar(DateOnly first)
    {
        DateOnly weekday = first.DayOfWeek switch { DayOfWeek.Saturday => first.AddDays(2), DayOfWeek.Sunday => first.AddDays(1), _ => first };
        DateOnly monday = weekday.AddDays(DayOfWeek.Monday - weekday.DayOfWeek);
        return [.. Enumerable.Range(0, DayColumns).Select(i => monday.AddDays((i / 5 * 7) + (i % 5)))];
    }

    private static FormData Summary(DemoState state, CountedMonth counted)
    {
        DateOnly begins = state.Days[0].Date;
        DateOnly cutOff = begins.AddDays((DayOfWeek.Friday - begins.DayOfWeek + 7) % 7);
        DateOnly next = counted.First.AddMonths(1);
        BySex<int> enrolment = Sexes(counted.Register, x => x.FirstDay <= cutOff);
        BySex<int> late = Sexes(counted.Register, x => x.FirstDay > cutOff && x.FirstDay >= counted.First && x.FirstDay < next);
        BySex<int> registered = counted.Attendance.RegisteredAtEndOfMonth;
        return FormData.Object(
            ("enrolment", BySex(enrolment.Male, enrolment.Female)),
            ("lateEnrolment", BySex(late.Male, late.Female)),
            ("registered", BySex(registered.Male, registered.Female)),
            ("percentOfEnrolment", Parts(
                Percent(registered.Male, enrolment.Male), Percent(registered.Female, enrolment.Female), Percent(registered.Total, enrolment.Total))),
            ("averageDailyAttendance", Average(counted)),
            ("percentOfAttendance", PercentPresent(counted)),
            ("absentFiveDays", FormData.Blank),
            ("noLongerInSchool", BySex(0, 0)),
            ("transferredOut", BySex(0, 0)),
            ("transferredIn", FormData.Blank));
    }

    private static FormData Average(CountedMonth counted) =>
        counted.Attendance.Average is { } average ? Parts(average.Male, average.Female, average.Combined) : FormData.Blank;

    private static FormData PercentPresent(CountedMonth counted)
    {
        BySex<int> registered = counted.Attendance.RegisteredAtEndOfMonth;
        return counted.Attendance.Average is { } average
            ? Parts(Percent(average.Male, registered.Male), Percent(average.Female, registered.Female), Percent(average.Combined, registered.Total))
            : FormData.Blank;
    }

    private static IEnumerable<string> AboutTheMonth(DemoState state, CountedMonth counted)
    {
        ClassDay[] month = [.. state.Days.Where(day => day.Date.Year == counted.First.Year && day.Date.Month == counted.First.Month)];
        foreach (ClassDay day in month.Where(day => day.NoClassReason is not null))
        {
            yield return $"{Say.Day(day.Date)} had no classes: {day.NoClassReason}.";
        }

        int unfinished = month.Count(day => day.NoClassReason is null) - counted.Days.Count;
        if (unfinished > 0)
        {
            yield return $"{unfinished.ToString(CultureInfo.InvariantCulture)} class day{(unfinished == 1 ? " is" : "s are")} not finished, so {(unfinished == 1 ? "it is" : "they are")} not counted. Finish the marks on the Attendance page.";
        }
    }

    private static decimal? Percent(decimal part, int all) => all == 0 ? null : part * 100 / all;

    private static FormData Parts(decimal? male, decimal? female, decimal? total) =>
        FormData.Object(("male", Two(male)), ("female", Two(female)), ("total", Two(total)));

    private static FormData Two(decimal? value) => FormData.Number(value is { } known ? Math.Round(known, 2, MidpointRounding.AwayFromZero) : null);

    private static FormData BySex(decimal male, decimal female) =>
        FormData.Object(("male", FormData.Number(male)), ("female", FormData.Number(female)), ("total", FormData.Number(male + female)));

    private static FormData Total(CountedMonth counted, Func<LearnerAttendance, int> days) => BySex(
        counted.Attendance.Learners.Where(l => l.Sex == Sex.Male).Sum(days), counted.Attendance.Learners.Where(l => l.Sex == Sex.Female).Sum(days));

    private static BySex<int> Sexes(IReadOnlyList<(Learner Learner, DateOnly FirstDay)> listed, Func<(Learner Learner, DateOnly FirstDay), bool> include) =>
        new(listed.Count(x => x.Learner.Sex == Sex.Male && include(x)), listed.Count(x => x.Learner.Sex == Sex.Female && include(x)));

    private static FormData Count(IReadOnlyList<(Learner Learner, DateOnly FirstDay)> listed, Func<(Learner Learner, DateOnly FirstDay), bool> include)
    {
        BySex<int> counted = Sexes(listed, include);
        return BySex(counted.Male, counted.Female);
    }

    private static FormData Lines(IReadOnlyList<(Learner Learner, DateOnly FirstDay)> listed, Sex sex, Func<Learner, FormData> line) =>
        FormData.List(listed.Where(x => x.Learner.Sex == sex).Select(x => line(x.Learner)));

    private static IEnumerable<(string, FormData)> Blanks(params string[] names) => names.Select(name => (name, FormData.Blank));

    private static IEnumerable<FormData> FollowedByBlanks(this FormData first, int blanks) => Enumerable.Repeat(FormData.Blank, blanks).Prepend(first);
}
