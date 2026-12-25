using System.Globalization;

namespace PhSchool.Rules.Model;

/// <summary>What to call learners in a list where two of them go by the same name.</summary>
public static class Namesakes
{
    /// <summary>One learner as a reader sees them.</summary>
    /// <param name="Id">The learner.</param>
    /// <param name="Name">The name as it is shown.</param>
    /// <param name="Born">Null when it is not known or the reader may not see it.</param>
    /// <param name="Lrn">Null when there is none or the reader may not see it.</param>
    public sealed record Shown(string Id, string Name, DateOnly? Born, string? Lrn);

    /// <summary>
    /// A name for each learner. Only those who share theirs get more: the birth date, or the LRN when the date is the same
    /// or missing, or the code of the record when neither tells them apart.
    /// </summary>
    /// <param name="learners">Everybody who could be taken for one of the others.</param>
    /// <param name="code">What the screens call the record of an id.</param>
    public static IReadOnlyDictionary<string, string> TellApart(IEnumerable<Shown> learners, Func<string, string> code)
    {
        ArgumentNullException.ThrowIfNull(learners);
        ArgumentNullException.ThrowIfNull(code);
        Dictionary<string, string> labels = [];
        foreach (List<Shown> same in learners.GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()))
        {
            foreach (Shown one in same)
            {
                labels[one.Id] = same.Count == 1 ? one.Name : $"{one.Name}, {WhatDiffers(one, [.. same.Where(o => o != one)], code)}";
            }
        }

        return labels;
    }

    private static string WhatDiffers(Shown one, List<Shown> others, Func<string, string> code)
    {
        if (one.Born is { } born && !others.Exists(o => o.Born == born))
        {
            return $"born {born.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        return one.Lrn is { } lrn && !others.Exists(o => o.Lrn == lrn) ? $"LRN {lrn}" : code(one.Id);
    }
}
