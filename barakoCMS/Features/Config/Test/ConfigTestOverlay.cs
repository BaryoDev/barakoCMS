using System.Text.Json;
using barakoCMS.Core.Interfaces;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The document a test run applies in the scratch tenant: the tenant's own configuration, with each section the
/// candidate document carries taken from the candidate instead, minus what a test run does not apply.
/// </summary>
/// <remarks>
/// A section the candidate carries means exactly these documents, as it does for an apply, so the candidate's section
/// replaces the tenant's. A section the candidate leaves out stays as the tenant has it.
/// </remarks>
internal static class ConfigTestOverlay
{
    /// <summary>Sections a case does not test: it runs as the system, so roles and rules are never asked.</summary>
    private static readonly string[] SystemActorSections = ["roles", "permissionRules"];

    /// <summary>The most notes one run says. The sections are a short list, so this is never reached by a host.</summary>
    private const int MaxNotes = 20;

    public const string CopiedNote =
        "Requests, email templates, entries, users and files are not copied into a test run, so a step that needs one fails there.";

    public const string ModuleNote = "Workflows a module seeds are not copied into a test run.";

    public static (JsonElement Document, List<string> Notes) Build(
        ConfigExportResponse real, ParsedConfig candidate, IEnumerable<IConfigProvider> providers)
    {
        var notes = new List<string>();
        var skipped = providers.Where(p => !p.AppliesAsHost || SystemActorSections.Contains(p.Section, StringComparer.Ordinal)).ToList();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", ConfigDocument.CurrentVersion);
            foreach (var (name, documents) in Merge(real, candidate))
            {
                if (skipped.Any(p => p.Section == name))
                {
                    notes.Add(NotApplied(name, skipped.First(p => p.Section == name)));
                    continue;
                }

                writer.WritePropertyName(name);
                writer.WriteStartObject();
                foreach (var (key, document) in documents)
                {
                    writer.WritePropertyName(key);
                    document.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        notes.AddRange(real.Withheld.Select(s => $"{s}: not copied into the test, since this caller cannot read it."));
        notes.Add(CopiedNote);
        notes.Add(ModuleNote);
        notes.AddRange(GapNotes(real, MaxNotes - notes.Count));
        using var parsed = JsonDocument.Parse(stream.ToArray());
        return (parsed.RootElement.Clone(), notes);
    }

    /// <summary>What the export says it could not carry, as notes, cut to <paramref name="room"/> with a last note that counts the rest.</summary>
    private static List<string> GapNotes(ConfigExportResponse real, int room)
    {
        var gaps = real.Gaps.OrderBy(g => g.Key, StringComparer.Ordinal)
            .SelectMany(g => g.Value.Select(gap => $"{g.Key}: {ConfigTestText.Clean(gap, 300)}"))
            .ToList();
        room = Math.Max(room, 1);
        return gaps.Count <= room
            ? gaps
            : [.. gaps.Take(room - 1), $"{gaps.Count - (room - 1)} more things the tenant holds were not copied, and are not listed."];
    }

    private static string NotApplied(string section, IConfigProvider provider) =>
        provider.AppliesAsHost
            ? $"{section}: not applied in a test run, since a case runs as the system and does not test permissions."
            : $"{section}: not applied in a test run, since it is written for a signed-in caller.";

    private static IEnumerable<(string Name, IEnumerable<KeyValuePair<string, JsonElement>> Documents)> Merge(
        ConfigExportResponse real, ParsedConfig candidate)
    {
        foreach (var (name, section) in real.Sections.Where(s => !candidate.Sections.ContainsKey(s.Key)).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            yield return (name, section.ValueKind == JsonValueKind.Object ? section.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, p.Value)) : []);
        }

        foreach (var (name, documents) in candidate.Sections.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            yield return (name, documents);
        }
    }
}
