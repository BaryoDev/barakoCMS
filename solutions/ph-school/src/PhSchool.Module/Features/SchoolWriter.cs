using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Events;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Http;

namespace PhSchool.Module.Features;

/// <summary>What an endpoint wrote, or why it was refused.</summary>
internal sealed record WriteResult(int Status, IReadOnlyList<string> Errors, Content? Entry)
{
    /// <summary>Whether it was refused because the caller's role may not write a field that was sent. Any entry with that field is refused the same.</summary>
    public bool LosesAField { get; init; }
}

/// <summary>Writes entries the way core's own routes do, so an endpoint is held to the same roles, field rules and hooks as any other caller.</summary>
internal sealed class SchoolWriter(
    IDocumentSession session, IContentCreator creator, SchoolCaller caller, ISensitivityService sensitivity, IRuleEngine rules,
    IContentValidatorService validator, IContentLifecycleRunner lifecycle, IContentWriter writer)
{
    /// <summary>Checks and saves one new entry.</summary>
    public async Task<WriteResult> CreateAsync(HttpContext http, string type, Dictionary<string, object> data, CancellationToken ct)
    {
        var result = await StageAsync(http, type, data, ct);
        if (result.Entry is not null)
        {
            await session.SaveChangesAsync(ct);
        }

        return result;
    }

    /// <summary>Checks one new entry and leaves the saving to the caller.</summary>
    /// <remarks>
    /// Core leaves out what the caller's role may not write and saves the rest. A charge without its fee would be charged
    /// again by the next run, so here an entry is saved whole or not at all.
    /// </remarks>
    public async Task<WriteResult> StageAsync(HttpContext http, string type, Dictionary<string, object> data, CancellationToken ct)
    {
        var sent = data.Keys.ToList();
        IReadOnlyList<string> lost = [];
        var request = new ContentCreateRequest
        {
            ContentType = type,
            Data = data,
            Permitted = async (r, token) =>
            {
                lost = [.. sent.Where(f => !r.Data.ContainsKey(f))];
                return lost.Count == 0 && await caller.MayAsync(http.User, "create", new Content { ContentType = r.ContentType, Data = r.Data }, token);
            },
        };
        http.User.TryGetUserId(out var userId);
        var errors = await creator.CheckAsync(request, userId, http, null, ct);
        if (lost.Count > 0)
        {
            return new WriteResult(403, [Loses(type, lost)], null) { LosesAField = true };
        }

        return errors.Count > 0
            ? new WriteResult(request.Forbidden ? 403 : 400, errors, null)
            : new WriteResult(200, [], await creator.StageAsync(request, userId, null, ct));
    }

    private static string Loses(string type, IReadOnlyList<string> fields) =>
        $"Nothing was saved. Your role may not write {string.Join(" and ", fields.Select(f => $"'{f}'"))} of '{type}', and the entry would be wrong without it. Ask whoever looks after the roles of the school.";

    /// <summary>Checks a change to some fields of an entry and leaves the saving to the caller.</summary>
    public async Task<WriteResult> StageChangeAsync(HttpContext http, Content entry, IReadOnlyDictionary<string, object> changes, CancellationToken ct)
    {
        http.User.TryGetUserId(out var userId);
        var data = new Dictionary<string, object>(entry.Data);
        foreach (var (field, value) in changes)
        {
            data[field] = value;
        }

        await sensitivity.ApplyWriteAsync(entry, data, http, ct);
        if (!await caller.MayAsync(http.User, "update", entry, ct))
        {
            return new WriteResult(403, ["Forbidden."], null);
        }

        var ruled = data.ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
        var passed = await rules.EvaluateAsync(RuleWhen.Save, new RuleContext(entry.ContentType, entry.Id, ruled, entry, null, null, null, userId, session), ct);
        if (!passed.Passed)
        {
            return new WriteResult(422, [passed.Message ?? "A rule of the school refused it."], null);
        }

        data = ruled.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!);
        var (isValid, errors) = await validator.ValidateAsync(entry.ContentType, data, entry, http.User);
        IReadOnlyList<string> refused = isValid ? await lifecycle.RunBeforeSaveAsync(entry.ContentType, entry.Id, data, entry.Data, userId, ct) : errors;
        if (refused.Count > 0)
        {
            return new WriteResult(400, refused, null);
        }

        var name = entry.ContentType;
        var type = await session.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == name, ct);
        var searched = type.Fields.Where(PublicFields.InSearchText).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await writer.AppendAsync(entry, new ContentUpdated(entry.Id, data, userId, SearchTextBuilder.Build(data, searched), DateTime.UtcNow), ct);
        return new WriteResult(200, [], entry);
    }
}
