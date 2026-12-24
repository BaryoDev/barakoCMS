using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>One learning area of a section.</summary>
/// <param name="Id">The class.</param>
/// <param name="Entry">The class as it is stored.</param>
/// <param name="Subject">The subject it teaches.</param>
/// <param name="Area">The name of the subject.</param>
/// <param name="Group">The row of weights, or null when neither the class nor the name of the subject says it.</param>
/// <param name="Units">The units, where a grade level counts by them.</param>
/// <param name="Whole">The area this is a part of, such as MAPEH.</param>
/// <param name="TermsTaught">The terms it is taught in, or null for all.</param>
/// <param name="TeacherName">Who teaches it.</param>
internal sealed record SheetClass(
    Guid Id, Content Entry, Guid Subject, string Area, LearningAreaGroup? Group, decimal? Units, string? Whole, IReadOnlyList<int>? TermsTaught, string? TeacherName)
{
    /// <summary>Whether both teach the same learning area. A school may have entered a subject once for every section.</summary>
    public bool TeachesSameAs(SheetClass other) => Subject == other.Subject || string.Equals(Area, other.Area, StringComparison.OrdinalIgnoreCase);
}

internal static class SheetClasses
{
    /// <summary>By learning area, a part of one beside its other parts.</summary>
    public static async Task<IReadOnlyList<SheetClass>> ReadAsync(SchoolEntries entries, IReadOnlyList<Content> classes, GradeLevel gradeLevel, CancellationToken ct)
    {
        var subjects = await entries.TargetsAsync(classes, "Subject", ct);
        var wholes = await entries.TargetsAsync(classes, "PartOf", ct);
        return
        [
            .. classes.Select(entry =>
            {
                var read = new EntryReader(entry, SchoolTypes.Class);
                var subject = read.RequiredReference("Subject");
                var area = new EntryReader(subjects[subject], SchoolTypes.Subject).RequiredText("Name");
                var whole = read.Reference("PartOf") is { } id ? new EntryReader(wholes[id], SchoolTypes.Subject).RequiredText("Name") : null;
                return new SheetClass(
                    entry.Id, entry, subject, area,
                    read.Choice("WeightGroup", Choices.WeightGroups) ?? LearningAreas.GroupOf(area, gradeLevel) ?? (whole is null ? null : LearningAreas.GroupOf(whole, gradeLevel)),
                    read.Decimal("Units"), whole, TermsTaughtOf(read), SchoolMapper.ToName(read.Text("TeacherName")));
            }).OrderBy(c => c.Whole ?? c.Area, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Area, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static IReadOnlyList<int>? TermsTaughtOf(EntryReader taught) =>
        taught.Text("TermsTaught") is { } terms ? [.. terms.Split(',').Select(int.Parse).Distinct().Order()] : null;
}
