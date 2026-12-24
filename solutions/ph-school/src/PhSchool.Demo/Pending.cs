namespace PhSchool.Demo;

/// <summary>What each school form still needs before it can be filled in.</summary>
internal static class Pending
{
    public static FormSlot[] Forms(DemoState state)
    {
        ClassRow[] rows = [.. ClassSheets.Build(state).Rows];
        int noLrn = rows.Count(r => r.Lrn is null);
        string[] classList = [$"{rows.Length} learners with name, sex and birth date"];
        string[] lrnGap = noLrn > 0 ? [$"LRN of {noLrn} learner{(noLrn == 1 ? "" : "s")}"] : [];
        int daysTaken = state.Days.Count(d => d.Marks.Count > 0);
        string[] days = [$"{daysTaken} days of attendance"];
        const string counts = "A blank for three terms. This one counts by the old descriptors";
        const string waiting = "Waiting for the official blank";
        const string fillable = "Official blank. Pick it above";
        return
        [
            new("SF1", "School register", classList, [.. lrnGap, "Address, parents and guardian"], waiting),
            new("SF2", "Daily attendance report", [.. classList, .. days], lrnGap, waiting),
            new("SF3", "Books issued and returned", classList, [.. lrnGap, "List of books given out"], waiting),
            new("SF4", "Monthly learner movement and attendance", days, ["The other sections of the school"], waiting),
            new("SF5", "Report on promotion", [.. classList, "General average and action taken"], [.. lrnGap, counts], fillable),
            new("SF6", "Summary of the report on promotion", ["Actions taken in this class"], [counts, "The other sections of the school"], fillable),
            new("SF7", "School personnel list", [], ["Teachers and their loads"], waiting),
            new("SF8", "Health and nutrition report", [.. classList, "Made-up height and weight"], [.. lrnGap, "Nutritional status, read from tables by a health worker"], fillable),
            new("SF9", "Report card", [.. classList, .. days, "Term grades"], lrnGap, "Waiting for the official blank. The Report card page uses a school layout"),
            new("SF10", "Permanent academic record", classList, [.. lrnGap, "A decision on how three terms go in four quarter columns", "Records from earlier schools"], fillable),
        ];
    }
}
