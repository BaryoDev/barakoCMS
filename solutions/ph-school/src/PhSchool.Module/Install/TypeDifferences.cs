using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Models;

namespace PhSchool.Module.Install;

/// <summary>How a stored content type differs from the one this version declares.</summary>
internal static class TypeDifferences
{
    /// <summary>
    /// Differences that would make school entries unreadable. A type like that is somebody else's, and
    /// adding fields to it would mix the two.
    /// </summary>
    public static IEnumerable<string> Clashes(ContentTypeDefinition stored, ContentTypeDefinition wanted)
    {
        if (stored.Name != wanted.Name)
        {
            yield return $"This school already has a content type named '{stored.Name}', which is spelled '{wanted.Name}' here.";
        }

        // Two fields in common say it is the school's own type from an earlier version.
        if (stored.Fields.Count(s => wanted.Fields.Any(w => Same(s, w))) < Math.Min(2, wanted.Fields.Count))
        {
            yield return $"This school already has another content type named '{wanted.Name}'.";
        }

        foreach (var field in wanted.Fields)
        {
            if (stored.Fields.FirstOrDefault(s => string.Equals(s.Name, field.Name, StringComparison.OrdinalIgnoreCase)) is { } held && !Same(held, field))
            {
                yield return $"'{wanted.Name}.{held.Name}' holds {Kind(held)} here and has to be '{field.Name}' holding {Kind(field)}.";
            }
        }
    }

    /// <summary>Differences the school may have made on purpose, and rules an earlier version did not have.</summary>
    public static IEnumerable<string> LeftAsIs(ContentTypeDefinition stored, ContentTypeDefinition wanted)
    {
        foreach (var held in stored.Fields)
        {
            var field = wanted.Fields.FirstOrDefault(f => f.Name == held.Name);
            if (field is null)
            {
                if (held.IsRequired)
                {
                    yield return $"{stored.Name}.{held.Name} is required here, and this version does not use it.";
                }

                continue;
            }

            foreach (var difference in FieldDifferences(held, field))
            {
                yield return $"{stored.Name}.{held.Name} {difference}.";
            }
        }

        foreach (var rule in (wanted.Uniqueness ?? []).Where(w => (stored.Uniqueness ?? []).All(s => !SameRule(s, w))))
        {
            yield return $"{stored.Name} has no rule that allows one entry for each {string.Join(", ", rule.Fields)}.";
        }

        foreach (var rule in (stored.Uniqueness ?? []).Where(s => (wanted.Uniqueness ?? []).All(w => !SameRule(s, w))))
        {
            yield return $"{stored.Name} still allows only one entry for each {string.Join(", ", rule.Fields)}, which this version does not ask for.";
        }

        var steps = (stored.Lifecycle?.Transitions ?? []).Select(Step).ToHashSet();
        if (wanted.Lifecycle is { } lifecycle && !lifecycle.Transitions.Select(Step).All(steps.Contains))
        {
            yield return $"{stored.Name} has other status steps than this version.";
        }
    }

    /// <summary>Whether a type does to its entries what the declared one does. Its words and who may see a field can differ.</summary>
    public static bool IsAsDeclared(ContentTypeDefinition stored, ContentTypeDefinition wanted) => Working(stored) == Working(wanted);

    /// <summary>What a type does, written one way: the names and the fields in order, and nothing that is empty.</summary>
    private static string Working(ContentTypeDefinition type)
    {
        var all = JsonSerializer.SerializeToNode(type)!.AsObject();
        foreach (var name in (string[])["Id", "DisplayName", "Description", "Icon", "CreatedAt", "UpdatedAt", "Fields"])
        {
            all.Remove(name);
        }

        var fields = type.Fields.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f =>
        {
            var field = JsonSerializer.SerializeToNode(f)!.AsObject();
            foreach (var name in (string[])["DisplayName", "Editor", "Section", "Sensitivity", "VisibleToRoles", "Mask"])
            {
                field.Remove(name);
            }

            return Sorted(field);
        });
        return $"{Sorted(all)} {string.Join(' ', fields)}";
    }

    private static string Sorted(JsonNode? node) => node switch
    {
        JsonObject o => $"{{{string.Join(',', o.Where(p => p.Value is not null and not JsonArray { Count: 0 } and not JsonObject { Count: 0 }).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{Sorted(p.Value)}"))}}}",
        JsonArray a => $"[{string.Join(',', a.Select(Sorted))}]",
        _ => node?.ToJsonString() ?? "null",
    };

    private static IEnumerable<string> FieldDifferences(FieldDefinition stored, FieldDefinition wanted)
    {
        if (stored.IsRequired != wanted.IsRequired)
        {
            yield return stored.IsRequired ? "is required here and optional in this version" : "is optional here and required in this version";
        }

        if (stored.Sensitivity != wanted.Sensitivity || !stored.VisibleToRoles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(wanted.VisibleToRoles))
        {
            yield return "is shown to other roles than in this version";
        }

        var absent = (wanted.Options ?? []).Select(o => o.Value).Except((stored.Options ?? []).Select(o => o.Value)).ToList();
        if (absent.Count > 0)
        {
            yield return $"does not offer {string.Join(", ", absent)}";
        }
    }

    private static bool Same(FieldDefinition stored, FieldDefinition wanted) =>
        stored.Name == wanted.Name
        && string.Equals(stored.Type, wanted.Type, StringComparison.OrdinalIgnoreCase)
        && string.Equals(stored.ReferenceType ?? string.Empty, wanted.ReferenceType ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    public static bool SameRule(UniquenessRule a, UniquenessRule b) =>
        a.WhenState == b.WhenState && a.Fields.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b.Fields);

    private static string Step(StateTransition t) => $"{t.Name}:{t.From}:{t.To}:{string.Join(',', t.RequiredFields ?? [])}";

    private static string Kind(FieldDefinition field) =>
        string.IsNullOrEmpty(field.ReferenceType) ? field.Type : $"a {field.Type} to {field.ReferenceType}";
}
