using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.Features;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Forms;

/// <summary>What the caller may see of the entries a form or a list is made of.</summary>
internal sealed class LearnerSight(SchoolCaller caller, ISensitivityService sensitivity)
{
    private static readonly string[] HiddenFromSome = ["Lrn", "BirthDate"];

    /// <summary>A form shows the LRN and birth date, so a role that may not see them may not have the form.</summary>
    public async Task<bool> SeesAllAsync(IEnumerable<Content> learners, HttpContext http, CancellationToken ct)
    {
        foreach (var learner in learners)
        {
            var shown = await ShownAsync(learner, http, ct);
            if (!await caller.MayAsync(http.User, "read", learner, ct) || HiddenFromSome.Any(f => learner.Data.ContainsKey(f) && !shown.ContainsKey(f)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>An entry without the values this caller may not see.</summary>
    public async Task<EntryReader> AsShownAsync(Content entry, HttpContext http, CancellationToken ct) =>
        new(entry.Id, entry.ContentType, await ShownAsync(entry, http, ct));

    private async Task<Dictionary<string, object>> ShownAsync(Content entry, HttpContext http, CancellationToken ct)
    {
        var shown = new Dictionary<string, object>(entry.Data);
        await sensitivity.ApplyAsync(entry, shown, http, ct);
        return shown;
    }
}
