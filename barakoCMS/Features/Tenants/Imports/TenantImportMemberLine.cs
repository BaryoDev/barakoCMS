using System.Text.Json;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// One line of <c>members.ndjson</c> as the import reads it: the seven names the export writes and nothing else. Nothing here is
/// a <see cref="User"/> or a <see cref="Membership"/>, so a name a line has beyond the seven has nowhere to go.
/// </summary>
/// <param name="UserId">The id the line names, or <see cref="Guid.Empty"/>. Never used to find an account.</param>
/// <param name="Email">As the line has it, not yet normalized. Null when the line has none.</param>
/// <param name="DisplayName">As the line has it, not yet cleaned.</param>
/// <param name="Roles">The role names of the line, each once.</param>
/// <param name="Status">The status the line names.</param>
/// <param name="JoinedAt">When the line says the person joined, or null when it has no time.</param>
/// <param name="Profile">The profile as the line has it, or null for none. Not yet checked.</param>
/// <param name="ProfileMalformed">True when the profile held a name twice or more attributes than a profile may. It is dropped whole.</param>
/// <param name="ExtraNames">How many names the line has that are not one of the seven. Their values are skipped and never read.</param>
internal sealed record TenantImportMemberLine(
    Guid UserId, string? Email, string? DisplayName, IReadOnlyList<string> Roles, MembershipStatus Status, DateTime? JoinedAt,
    Dictionary<string, string>? Profile, bool ProfileMalformed, int ExtraNames)
{
    private static readonly HashSet<string> Names =
        new(["userId", "email", "displayName", "roles", "status", "joinedAt", "profile"], StringComparer.Ordinal);

    /// <summary>
    /// Reads a line over <see cref="Utf8JsonReader"/> with an allow list. A name that is not on the list is counted and its value
    /// skipped. A name twice, a value of another type than the export writes, a status that is not one of the three, or a time
    /// that is not a time stops the job with <see cref="TenantImportMessages.BadRow"/>, whatever the line says.
    /// </summary>
    public static TenantImportMemberLine Read(ReadOnlySpan<byte> json)
    {
        try
        {
            return Parse(json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            // Never the exception: the reader's text can quote the line.
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }
    }

    private static TenantImportMemberLine Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = TenantImportLimits.MaxRowDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var (id, email, name, roles, status, joined) = (Guid.Empty, (string?)null, (string?)null, new List<string>(), (MembershipStatus?)null, (DateTime?)null);
        Dictionary<string, string>? profile = null;
        bool malformed = false;
        var extra = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var property = reader.GetString()!;
            reader.Read();
            if (!Names.Contains(property))
            {
                extra++;
                reader.Skip();
                continue;
            }

            if (!seen.Add(property))
            {
                throw new TenantImportStopException(TenantImportMessages.BadRow);
            }

            switch (property)
            {
                case "userId": id = ReadId(ref reader); break;
                case "email": email = ReadText(ref reader, nullable: true); break;
                case "displayName": name = ReadText(ref reader, nullable: true); break;
                case "roles": roles = ReadRoles(ref reader); break;
                case "status": status = ReadStatus(ref reader); break;
                case "joinedAt": joined = ReadTime(ref reader); break;
                default: (profile, malformed) = ReadProfile(ref reader); break;
            }
        }

        if (status is null)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        return new TenantImportMemberLine(id, email, name, roles, status.Value, joined, profile, malformed, extra);
    }

    private static Guid ReadId(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var id) ? id : throw new TenantImportStopException(TenantImportMessages.BadRow);

    private static string? ReadText(ref Utf8JsonReader reader, bool nullable) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null when nullable => null,
        _ => throw new TenantImportStopException(TenantImportMessages.BadRow),
    };

    private static List<string> ReadRoles(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var name = ReadText(ref reader, nullable: false)!;
            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>One of the three names the export writes, spelled as it writes it. A number or another case is not a status.</summary>
    private static MembershipStatus ReadStatus(ref Utf8JsonReader reader)
    {
        var text = ReadText(ref reader, nullable: false);
        foreach (var known in Enum.GetValues<MembershipStatus>())
        {
            if (string.Equals(text, known.ToString(), StringComparison.Ordinal))
            {
                return known;
            }
        }

        throw new TenantImportStopException(TenantImportMessages.BadRow);
    }

    private static DateTime ReadTime(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetDateTime(out var time))
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        return time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
    }

    /// <summary>
    /// The profile as an object of text values. A name twice, or more attributes than a profile may hold, marks it malformed: it is
    /// dropped whole and the rest is still skipped, so the memory a line costs is bounded by one profile's worth.
    /// </summary>
    private static (Dictionary<string, string>? Profile, bool Malformed) ReadProfile(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return (null, false);
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        var profile = new Dictionary<string, string>(StringComparer.Ordinal);
        var malformed = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            reader.Read();
            var value = ReadText(ref reader, nullable: false)!;
            if (profile.Count > CallerAttributes.MaxAttributes || !profile.TryAdd(name, value))
            {
                malformed = true;
            }
        }

        return (profile, malformed);
    }
}
