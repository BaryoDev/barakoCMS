using barakoCMS.Core.Interfaces;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>Refuses dates and settings of a school year that contradict each other, when they are entered.</summary>
internal sealed class SchoolYearHook : SchoolHook
{
    public override string ContentType => SchoolTypes.SchoolYear;

    protected override Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "StartYear").ToList();
        SchoolMapper.ToRestoredSubsidy(entry);
        if (SchoolMapper.ToDates(entry) is { } dates && dates.LastDay < dates.EnrolmentOpens)
        {
            errors.Add("Field 'EndsOn' comes before 'EnrolmentOpensOn'.");
        }

        var window = SchoolMapper.ToPostingWindow(entry);
        if (window.Until < window.From)
        {
            errors.Add($"Field 'PostUntil' comes before 'PostFrom'. With what is set, entries would be dated from {window.From:yyyy-MM-dd} to {window.Until:yyyy-MM-dd}.");
        }

        return Task.FromResult<IReadOnlyList<string>>(errors);
    }
}
