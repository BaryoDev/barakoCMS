using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Models;
using Marten;
using ContentDoc = barakoCMS.Models.Content;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Writes the rows of an archive into a claimed handle, one line at a time, on the chunk's session. Every line is hostile
/// until it has passed: it has the shape of one object, it decodes into the type this host maps for the source, it names the
/// handle, its id is one its source allows, and this host's policy for the source says what becomes of it. The source and its
/// type come from this host's own list through the runner and never from the file.
/// </summary>
/// <remarks>
/// A refusal is a <see cref="TenantImportStopException"/> with a fixed sentence. Nothing of the line, an exception from the
/// serializer or the database reaches a message, a log, the job or the audit. Rows are staged with <c>Insert</c>, never
/// <c>Store</c>, so a row whose id exists fails the chunk instead of overwriting. An entry also gets new token values and the
/// event stream <see cref="TenantImportEntryStreams"/> builds, in the same transaction.
/// </remarks>
internal sealed class TenantImportRowWriter(IDocumentStore store, TimeProvider clock, barakoCMS.Modules.ModuleCatalogue? catalogue = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : ITenantImportWriter
{
    private readonly ConcurrentDictionary<Type, Func<object, object?>> _idReaders = new();
    private readonly TenantImportEntryStreams _streams = new(store, clock, configuration);
    private readonly TenantImportMembers _members = new(clock);
    private readonly TenantImportFiles _files = new();

    /// <summary>True, because the writer writes everything an import has to write. A test sets it false to show the gate the runner and the start route keep.</summary>
    public bool Available { get; init; } = true;

    public async ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct)
    {
        if (!line.Policy.WritesRows)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        if (line.Source.DocumentType is not { } type)
        {
            TenantImportCounters.Stage(line, store.Options.DatabaseSchemaName);
            return TenantImportLineResult.Written;
        }

        // A member line is read by an allow list and never decoded: it has no user or membership to become.
        if (type == typeof(Membership))
        {
            return await _members.WriteAsync(line, ct);
        }

        // A file line is read by an allow list and never decoded: the file store makes the record and picks where the bytes go.
        if (string.Equals(type.FullName, CoreTenantImportPolicies.StoredFileSource, StringComparison.Ordinal))
        {
            return await _files.WriteAsync(line, ct);
        }

        TenantImportRowShape.Check(line.Json.Span);
        var row = Decode(type, TenantImportRedaction.Apply(line.Json, line.Export, line.Warnings));
        if (!line.Source.IsRowOf(row, line.Handle))
        {
            throw new TenantImportStopException(TenantImportMessages.OtherTenantRow);
        }

        CheckId(type, row);
        return line.Policy.Kind switch
        {
            TenantImportKind.Import => await InsertAsync(line, row, ct),
            TenantImportKind.OnlyWhenFinished => await FinishedOnlyAsync(line, type, row, ct),
            TenantImportKind.Apply => await ApplyAsync(line, row, ct),
            _ => throw new TenantImportStopException(TenantImportMessages.NotAccepted),
        };
    }

    private async ValueTask<TenantImportLineResult> InsertAsync(TenantImportLine line, object row, CancellationToken ct)
    {
        var adjust = new TenantImportAdjust(clock.GetUtcNow(), line.EnableWorkflows, line.Session, catalogue, line.Warnings);
        line.Policy.Adjust?.Invoke(row, adjust);
        if (line.Policy.Check is { } check)
        {
            await check(row, adjust, ct);
        }

        if (row is ContentDoc entry)
        {
            await _streams.StageAsync(line, entry, ct);
        }

        line.Session.InsertObjects([row]);
        return TenantImportLineResult.Written;
    }

    /// <summary>A row of running work is written only when its stored state says the work is over. Any other row is counted and left out.</summary>
    private async ValueTask<TenantImportLineResult> FinishedOnlyAsync(TenantImportLine line, Type type, object row, CancellationToken ct)
    {
        if (line.Policy.Finished is not { } finished)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        var state = type.GetProperty(finished.Member, BindingFlags.Public | BindingFlags.Instance)?.GetValue(row);
        if (state is null || !(state.GetType().IsEnum || state is int or long or short or byte))
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        return finished.IsFinished(Convert.ToInt64(state, CultureInfo.InvariantCulture))
            ? await InsertAsync(line, row, ct)
            : TenantImportLineResult.SkippedRunning;
    }

    /// <summary>The tenant row is not written. Its name and branding go onto the row the start claimed, cleaned and checked.</summary>
    private static async Task<TenantImportLineResult> ApplyAsync(TenantImportLine line, object row, CancellationToken ct)
    {
        if (row is not Tenant archived)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        var claimed = await line.Session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == line.Handle, ct)
                      ?? throw new TenantImportStopException(TenantImportMessages.TenantGone);
        TenantImportTenantRow.Apply(archived, claimed, line.Warnings);
        line.Session.Store(claimed);
        return TenantImportLineResult.Written;
    }

    private object Decode(Type type, ReadOnlyMemory<byte> json)
    {
        try
        {
            using var stream = MemoryMarshal.TryGetArray(json, out var segment)
                ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
                : new MemoryStream(json.ToArray(), writable: false);
            return store.Options.Serializer().FromJson(type, stream) ?? throw new TenantImportStopException(TenantImportMessages.BadRow);
        }
        catch (Exception e) when (e is not (OperationCanceledException or TenantImportStopException))
        {
            // Never the exception: the serializer's text can quote the line.
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }
    }

    /// <summary>A row has an id, and a row of a source whose id is derived from the handle has that one. Not left to Marten, which gives an empty one a new id.</summary>
    private void CheckId(Type type, object row)
    {
        var id = _idReaders.GetOrAdd(type, IdReaderOf)(row);
        var unset = id switch
        {
            null => true,
            Guid g => g == Guid.Empty,
            string s => string.IsNullOrWhiteSpace(s),
            int i => i == 0,
            long l => l == 0,
            _ => false,
        };
        if (unset)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRowId);
        }
    }

    private Func<object, object?> IdReaderOf(Type type) => TenantRowSource.MappingOf(store, type).IdMember switch
    {
        PropertyInfo property => row => property.GetValue(row),
        FieldInfo field => row => field.GetValue(row),
        _ => throw new TenantImportStopException(TenantImportMessages.NotAccepted),
    };
}

/// <summary>Checks that a line is one JSON object of a bounded depth with nothing after it, before anything decodes it.</summary>
internal static class TenantImportRowShape
{
    public static void Check(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = TenantImportLimits.MaxRowDepth });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new TenantImportStopException(TenantImportMessages.BadRow);
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && IsMetadata(ref reader))
                {
                    throw new TenantImportStopException(TenantImportMessages.BadRow);
                }
            }
        }
        catch (JsonException)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }
    }

    /// <summary>A top level name that starts with a dollar sign is a type or reference marker. No row names its type, this host does.</summary>
    private static bool IsMetadata(ref Utf8JsonReader reader) =>
        reader.ValueIsEscaped ? (reader.GetString() ?? string.Empty).StartsWith('$') : reader.ValueSpan.Length > 0 && reader.ValueSpan[0] == (byte)'$';
}

/// <summary>The part of the archive's tenant row an import uses: the name and the branding, cleaned and cut as a tenant write is.</summary>
internal static class TenantImportTenantRow
{
    public const string NameDropped = "tenantNameDropped";
    public const string BrandingDropped = "tenantBrandingDropped";

    /// <summary>
    /// Puts the name and branding of <paramref name="archived"/> on <paramref name="claimed"/>. A name a tenant write would refuse
    /// (a blank one) is dropped and counted, and so is a branding entry with a blank name or a repeated one, or past the entry limit.
    /// </summary>
    public static void Apply(Tenant archived, Tenant claimed, IDictionary<string, long> warnings)
    {
        var name = TenantImportPlanner.Clean(archived.Name).Trim();
        if (name.Length == 0)
        {
            Count(warnings, NameDropped, 1);
        }
        else
        {
            claimed.Name = name;
        }

#pragma warning disable CS0618 // Branding is obsolete, and an import still carries it for a tenant that has one
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        long dropped = 0;
        foreach (var (key, value) in archived.Branding ?? [])
        {
            var cleanKey = TenantImportPlanner.Clean(key).Trim();
            if (cleanKey.Length == 0 || kept.Count >= TenantImportLimits.MaxBrandingEntries || !kept.TryAdd(cleanKey, TenantImportPlanner.Clean(value)))
            {
                dropped++;
            }
        }

        claimed.Branding = kept;
#pragma warning restore CS0618
        if (dropped > 0)
        {
            Count(warnings, BrandingDropped, dropped);
        }
    }

    private static void Count(IDictionary<string, long> warnings, string name, long by) =>
        warnings[name] = (warnings.TryGetValue(name, out var held) ? held : 0) + by;
}
