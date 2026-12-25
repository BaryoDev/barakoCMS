namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Billed learners by birth date, for comparing the ones born on one day or one typing mistake apart. A day with far
/// more learners than chance gives is a value that somebody filled in, and comparing those learners in pairs says nothing.
/// </summary>
internal sealed class Birthdays
{
    /// <summary>Working limits of this check and no official values. A real school has a handful on one day at most.</summary>
    public const int MostOnOneDay = 25;

    public const int MostOfOneName = 10;

    private readonly Dictionary<DateOnly, List<LearnerCase>> _byDay = [];

    public Birthdays(VoucherIndex index)
    {
        foreach (IGrouping<DateOnly, LearnerCase> day in index.OpenCases.Where(c => !c.NeverAttended).GroupBy(c => c.Learner!.BirthDate))
        {
            // Records with one name are already one finding, so one of them is enough here.
            List<LearnerCase> learners = [.. day.DistinctBy(c => (index.People[c.LearnerId].Key, index.People[c.LearnerId].MiddleName))];
            int sameFirstName = learners.GroupBy(c => index.People[c.LearnerId].FirstName, StringComparer.Ordinal).Max(g => g.Count());
            int sameSurname = learners.GroupBy(c => index.People[c.LearnerId].LastName, StringComparer.Ordinal).Max(g => g.Count());
            _byDay[day.Key] = learners;
            if (learners.Count > MostOnOneDay || sameFirstName > MostOfOneName || sameSurname > MostOfOneName)
            {
                Crowded[day.Key] = new Crowd(learners, sameFirstName, sameSurname);
            }
        }
    }

    public sealed record Crowd(IReadOnlyList<LearnerCase> Learners, int SameFirstName, int SameSurname);

    public Dictionary<DateOnly, Crowd> Crowded { get; } = [];

    /// <summary>Every two billed learners who are close enough to compare.</summary>
    public IEnumerable<(LearnerCase A, LearnerCase B)> Pairs()
    {
        foreach ((DateOnly born, List<LearnerCase> learners) in _byDay.Where(d => !Crowded.ContainsKey(d.Key)))
        {
            foreach (LearnerCase other in PersonKey.OneStepLater(born).SelectMany(On))
            {
                foreach (LearnerCase learner in learners)
                {
                    yield return (learner, other);
                }
            }

            for (int i = 0; i < learners.Count; i++)
            {
                for (int j = i + 1; j < learners.Count; j++)
                {
                    yield return (learners[i], learners[j]);
                }
            }
        }
    }

    /// <summary>Billed learners born on this day or one typing mistake from it.</summary>
    public IEnumerable<LearnerCase> Near(DateOnly born) =>
        Crowded.ContainsKey(born) ? [] : PersonKey.OneStepLater(born).Concat(PersonKey.OneStepEarlier(born)).Append(born).Distinct().SelectMany(On);

    private List<LearnerCase> On(DateOnly day) => Crowded.ContainsKey(day) ? [] : _byDay.GetValueOrDefault(day) ?? [];
}
