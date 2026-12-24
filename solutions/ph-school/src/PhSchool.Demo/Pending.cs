namespace PhSchool.Demo;

/// <summary>
/// Stand-ins for the form and grade rules until <c>PhSchool.Rules</c> has them.
/// No grading here: <see cref="TermGrade"/> says "not decided" and nothing else may guess.
/// </summary>
internal static class Pending
{
    public static NotDecided TermGrade() => new(
        "Not computed yet",
        "The grade rules are added last, so they can be tested against official examples nobody here has seen.");

    public static FormSlot[] Forms(DemoState state)
    {
        ClassRow[] rows = [.. ClassSheets.Build(state).Rows];
        int noLrn = rows.Count(r => r.Lrn is null);
        string[] classList = [$"{rows.Length} learners with name, sex and birth date"];
        string[] lrnGap = noLrn > 0 ? [$"LRN of {noLrn} learner{(noLrn == 1 ? "" : "s")}"] : [];
        int daysTaken = state.Days.Count(d => d.Marks.Count > 0);
        string[] days = [$"{daysTaken} days of attendance"];
        string grades = "Grades, until the grade rules are in";
        const string waiting = "Waiting for the official blank";
        const string fillable = "Official blank. Pick it above";
        const string seen = "Official blank seen. Not set up yet";
        return
        [
            new("SF1", "School register", classList, [.. lrnGap, "Address, parents and guardian"], waiting),
            new("SF2", "Daily attendance report", [.. classList, .. days], lrnGap, waiting),
            new("SF3", "Books issued and returned", classList, [.. lrnGap, "List of books given out"], waiting),
            new("SF4", "Monthly learner movement and attendance", days, ["The other sections of the school"], waiting),
            new("SF5", "Report on promotion", classList, [.. lrnGap, grades], fillable),
            new("SF6", "Summary of the report on promotion", [], [grades, "The other sections of the school"], seen),
            new("SF7", "School personnel list", [], ["Teachers and their loads"], waiting),
            new("SF8", "Health and nutrition report", classList, [.. lrnGap, "Height and weight"], seen),
            new("SF9", "Report card", [.. classList, .. days], [.. lrnGap, grades], waiting),
            new("SF10", "Permanent academic record", classList, [.. lrnGap, grades, "Records from earlier schools"], fillable),
        ];
    }
}
