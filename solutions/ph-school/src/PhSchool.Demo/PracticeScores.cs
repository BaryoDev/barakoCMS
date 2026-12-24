using System.Globalization;

namespace PhSchool.Demo;

/// <summary>Made-up raw scores. Only scores are made up here. Every grade comes from the grading rules.</summary>
internal static class PracticeScores
{
    private static readonly string[] Subjects =
    [
        "Filipino", "English", "Mathematics", "Science", "Araling Panlipunan", "Values Education", "TLE", "Music and Arts", "PE and Health",
    ];

    private static readonly ScoreItem[] Items =
    [
        new("Quiz 1", 10, ScoreKind.Written),
        new("Quiz 2", 15, ScoreKind.Written),
        new("Seatwork", 20, ScoreKind.Written),
        new("Project", 50, ScoreKind.Performance),
        new("Group work", 30, ScoreKind.Performance),
        new("Summative Test 1", 30, ScoreKind.FirstSummative),
        new("Summative Test 2", 30, ScoreKind.SecondSummative),
        new("Term Examination", 50, ScoreKind.TermExam),
    ];

    /// <summary>About how many of 100 points each learner gets, so that the class has high and low grades.</summary>
    private static readonly int[] Level = [90, 84, 80, 88, 80, 86, 95, 78, 83, 92, 87];

    /// <summary>Points off in one subject: one learner far below, one with two weak subjects.</summary>
    private static readonly Dictionary<(int Learner, string Subject), int> Weak = new()
    {
        [(3, "Mathematics")] = 28,
        [(5, "Mathematics")] = 14,
        [(5, "Science")] = 13,
    };

    /// <summary>Mathematics of the first term is nearly complete. The rest stops after the first three columns.</summary>
    public static List<ClassRecord> Records(IReadOnlyList<string> learners)
    {
        List<ClassRecord> records = [];
        foreach (string subject in Subjects)
        {
            for (int term = 1; term <= 3; term++)
            {
                bool nearlyComplete = subject == "Mathematics" && term == 1;
                records.Add(new ClassRecord($"{subject}-{term}".Replace(' ', '-'), subject, term, Items, term > 1
                    ? new Dictionary<string, decimal?[]>()
                    : learners.ToDictionary(id => id, id => nearlyComplete ? Mathematics(id) : FirstThree(id, subject))));
            }
        }

        return records;
    }

    public static Change Fill(DemoState state, string recordId)
    {
        string[] learners = [.. ClassSheets.ClassList(state).Select(x => x.Learner.Id)];
        int filled = 0;
        ClassRecord[] records =
        [
            .. state.Records.Select(record => recordId.Length > 0 && record.Id != recordId ? record : record with
            {
                Scores = learners.ToDictionary(id => id, id => Complete(record, id, ref filled)),
            }),
        ];
        return filled == 0
            ? Change.Refused(new FieldError("fill", "There is no empty box left."))
            : Change.Done(state with { Records = records }, $"Filled {filled} empty {(filled == 1 ? "box" : "boxes")} with made-up scores. Scores that were there stay the same.");
    }

    private static decimal?[] Complete(ClassRecord record, string learnerId, ref int filled)
    {
        decimal?[] scores = record.Scores.TryGetValue(learnerId, out decimal?[]? given) ? [.. given] : new decimal?[record.Items.Count];
        for (int i = 0; i < scores.Length; i++)
        {
            if (scores[i] is null)
            {
                scores[i] = Score(learnerId, record.Subject, record.Term, i);
                filled++;
            }
        }

        return scores;
    }

    private static decimal?[] FirstThree(string learnerId, string subject) =>
        [.. Items.Select((_, i) => i < 3 ? Score(learnerId, subject, 1, i) : (decimal?)null)];

    private static decimal?[] Mathematics(string learnerId) => learnerId switch
    {
        "learner-6" => [8, 12, 16, 40, 28, 29, 29, 40],
        _ => [.. Items.Select((_, i) => (learnerId, i) is ("learner-4", 1) or ("learner-9", 7) ? null : (decimal?)Score(learnerId, "Mathematics", 1, i))],
    };

    private static decimal Score(string learnerId, string subject, int term, int item)
    {
        int learner = int.TryParse(learnerId.AsSpan(learnerId.LastIndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 1;
        int points = Level[(learner - 1) % Level.Length] - Weak.GetValueOrDefault((learner, subject));
        int spread = (((learner * 7) + (subject.Length * 5) + (term * 11) + (item * 13)) % 15) - 7;
        decimal highest = Items[item].Highest;
        return Math.Clamp(Math.Round(highest * (points + spread) / 100, MidpointRounding.AwayFromZero), 0, highest);
    }
}
