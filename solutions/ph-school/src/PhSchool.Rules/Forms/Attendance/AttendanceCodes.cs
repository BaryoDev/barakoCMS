namespace PhSchool.Rules.Forms.Attendance;

/// <summary>What stands in the box of a learner and a class day on the attendance report in the school's own layout.</summary>
public static class AttendanceCodes
{
    public const string Absent = "x";

    /// <summary>
    /// A mark of our own. On the official senior high school form an empty box means present, and it names no code for a
    /// day before a learner came or after one left.
    /// </summary>
    public const string NotEnrolled = "N";

    /// <summary>Null for a learner who was there, tardy or not. Ask only for a day with classes.</summary>
    public static string? For(RegisteredLearner learner, DateOnly classDay)
    {
        if (!learner.IsOnRegister(classDay))
        {
            return NotEnrolled;
        }

        return learner.Entries.Any(entry => entry.Date == classDay && entry.Mark == AttendanceMark.Absent) ? Absent : null;
    }
}
