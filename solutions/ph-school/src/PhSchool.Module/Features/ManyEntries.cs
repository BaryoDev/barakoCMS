using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Events;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Install;

namespace PhSchool.Module.Features;

/// <summary>
/// Writes hundreds of new entries of one type inside a batch. Core reads the type, the caller and the rules again for
/// each entry, some thirty questions to the database. Here they are read once and the entries are saved together.
/// </summary>
/// <remarks>
/// The first entry of a type always goes through core, which refuses what it refuses for the type as a whole and holds
/// the type as it is until the batch ends. The others are written the short way only while the type is as this module
/// declares it. Whatever a school or another module added, such as a rule of its own, sends them all through core.
/// One per batch, and the caller calls <see cref="SaveAsync"/> before it reads what it wrote.
/// </remarks>
internal sealed class ManyEntries(
    IDocumentSession session, SchoolWriter writer, BatchTransaction batch, IPermissionResolver permissions, ISensitivityService sensitivity,
    IContentValidatorService validator, IEnumerable<IContentLifecycleHook> hooks, IConfiguration configuration, IEventEnvelopeContext? envelope = null)
{
    // The hooks whose checks are made here or by the caller, or that look at a change only.
    private static readonly Type[] Known = [typeof(SchoolEntryHook), typeof(LedgerEntryHook), typeof(FixedFieldsHook)];

    private readonly Dictionary<string, ContentTypeDefinition?> _types = new(StringComparer.Ordinal);
    private User? _caller;

    /// <summary>Checks a new entry and writes it now or with the next save.</summary>
    /// <param name="http">The request.</param>
    /// <param name="type">A type of this module.</param>
    /// <param name="data">The fields. What they refer to was read under a lock of this batch.</param>
    /// <param name="check">What the hook of the type checks and adds. Core asks the hook itself.</param>
    /// <param name="ct">Stops the reads.</param>
    public async Task<WriteResult> CreateAsync(
        HttpContext http, string type, Dictionary<string, object> data, Func<Dictionary<string, object>, Task<IReadOnlyList<string>>>? check, CancellationToken ct)
    {
        if (_types.GetValueOrDefault(type) is { } definition && await OfCallerAsync(http, definition, data, ct) is { } writable)
        {
            return await ShortAsync(http, definition, writable, check, ct);
        }

        var result = await writer.CreateAsync(http, type, data, ct);
        if (result.Entry is not null && !_types.ContainsKey(type))
        {
            _types[type] = await AsDeclaredAsync(type, ct);
        }

        return result;
    }

    public Task SaveAsync(CancellationToken ct) => session.SaveChangesAsync(ct);

    /// <summary>The fields with their defaults, or null when a role may not write one of them, which core then answers.</summary>
    private async Task<Dictionary<string, object>?> OfCallerAsync(HttpContext http, ContentTypeDefinition type, Dictionary<string, object> data, CancellationToken ct)
    {
        var writable = new Dictionary<string, object>(data);
        await sensitivity.ApplyWriteAsync(type, writable, existing: null, http, ct);
        if (writable.Count != data.Count)
        {
            _types[type.Name] = null;
            return null;
        }

        FieldDefaults.Apply(type.Fields, writable);
        return writable;
    }

    private async Task<WriteResult> ShortAsync(
        HttpContext http, ContentTypeDefinition type, Dictionary<string, object> data, Func<Dictionary<string, object>, Task<IReadOnlyList<string>>>? check, CancellationToken ct)
    {
        http.User.TryGetUserId(out var userId);
        _caller ??= await session.LoadAsync<User>(userId, ct);
        if (_caller is null || !await permissions.CanPerformActionAsync(_caller, type.Name, "create", new Content { ContentType = type.Name, Data = data }, ct))
        {
            return new WriteResult(403, ["Forbidden."], null);
        }

        // What an entry refers to is not looked up again: the caller read it, and the save asks once for all whether it is still there.
        var references = type.Fields.Where(f => f.Type == "reference").Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plain = new ContentTypeDefinition { Name = type.Name, DisplayName = type.DisplayName, Fields = [.. type.Fields.Where(f => !references.Contains(f.Name))] };
        var values = data.Where(d => !references.Contains(d.Key)).ToDictionary();
        var (isValid, errors) = await validator.ValidateFieldsAsync(plain, type.Name, values, existing: null, http.User);
        if (!isValid)
        {
            return new WriteResult(400, errors, null);
        }

        IReadOnlyList<string> refused = [.. SchoolEntryHook.Write(data, type), .. check is null ? [] : await check(data)];
        return refused.Count > 0 ? new WriteResult(400, refused, null) : new WriteResult(200, [], Stage(type, data, userId));
    }

    private Content Stage(ContentTypeDefinition type, Dictionary<string, object> data, Guid userId)
    {
        var searched = type.Fields.Where(PublicFields.InSearchText).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var made = new ContentCreated(
            Guid.NewGuid(), type.Name, data, ContentStatus.Draft, userId, SearchTextBuilder.Build(data, searched), SensitivityLevel.Public, DateTime.UtcNow);
        var entry = new Content();
        entry.Apply(made, made.OccurredAt);
        entry.LifecycleState = type.Lifecycle?.InitialState;
        batch.DeferStream(made.Id, made);
        session.Store(entry);
        return entry;
    }

    /// <summary>The stored type, or null when an entry of it needs more than is done here.</summary>
    private async Task<ContentTypeDefinition?> AsDeclaredAsync(string type, CancellationToken ct)
    {
        // Events of a station carry its number and its branch, which core gives.
        if (!batch.DefersStreams || envelope is null || envelope.NodeId != Guid.Empty || envelope.BranchId is not null
            || !configuration.GetValue(ContentWriter.DocumentTypesAppendKey, true)
            || hooks.Any(h => (h.ContentType == IContentLifecycleHook.AnyType || Named(h.ContentType)) && !Known.Contains(h.GetType())))
        {
            return null;
        }

        var ofSchool = await session.Query<ContentTypeDefinition>().ToListAsync(ct);
        var (_, ofAccount) = await AccountContentTypes.ForTenantAsync(session, ct);
        var isCounted = ofSchool.Concat(ofAccount.Select(t => t.Definition)).SelectMany(t => t.Fields).Any(f => f.Rollup is { } sum && Named(sum.From));
        return !isCounted && !ofAccount.Any(t => Named(t.Name))
            && ofSchool.Where(t => Named(t.Name)).ToList() is [var stored]
            && TypeDifferences.IsAsDeclared(stored, SchoolTypeDefinitions.All().Single(t => t.Name == type))
                ? stored
                : null;

        bool Named(string? name) => string.Equals(name, type, StringComparison.OrdinalIgnoreCase);
    }
}
