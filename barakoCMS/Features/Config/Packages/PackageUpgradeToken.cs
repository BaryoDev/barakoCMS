using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The token of an upgrade plan: a SHA-256 over what a reviewer saw, so an install that takes it back
/// proceeds only when the plan it stages is that one.
/// </summary>
/// <remarks>
/// <para>
/// Its input is the changes of each section (key, kind, summary, details) and the errors of the
/// section, every item with the choice made for it, the data steps listed with how many entries each
/// would change, and the hashes of both files. Notes are left out: they say what is worth
/// knowing and change nothing, and a note can name a title, which no decision rests on. The input is
/// canonical JSON, written in an order that does not depend on how the engine or the classifier
/// listed things, so a plan that is recomputed from a staged plan has the same token.
/// </para>
/// </remarks>
internal static class PackageUpgradeToken
{
    public static string Compute(
        IEnumerable<ConfigSectionPlanResponse> sections, IEnumerable<UpgradeItem> items, string fromHash, string toHash,
        IReadOnlyCollection<UpgradeDataStep>? dataSteps = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("from", fromHash);
            writer.WriteString("to", toHash);
            WriteSections(writer, sections);
            WriteItems(writer, items);
            WriteDataSteps(writer, dataSteps);
            writer.WriteEndObject();
        }

        var written = JsonSerializer.Deserialize<JsonElement>(stream.ToArray());
        return PackageHash.TryCanonical(written, out var canonical)
            ? PackageHash.Of(canonical)
            : throw new InvalidOperationException("The token input holds text that is not valid Unicode.");
    }

    private static void WriteSections(Utf8JsonWriter writer, IEnumerable<ConfigSectionPlanResponse> sections)
    {
        writer.WriteStartArray("sections");
        foreach (var section in sections.OrderBy(s => s.Section, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("section", section.Section);
            writer.WriteStartArray("changes");
            foreach (var change in section.Changes.OrderBy(c => c.Key, StringComparer.Ordinal).ThenBy(c => c.Kind, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("key", change.Key);
                writer.WriteString("kind", change.Kind);
                writer.WriteString("summary", change.Summary);
                WriteStrings(writer, "details", change.Details);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            WriteStrings(writer, "errors", section.Errors);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteItems(Utf8JsonWriter writer, IEnumerable<UpgradeItem> items)
    {
        writer.WriteStartArray("items");
        foreach (var item in items.OrderBy(i => i.Section, StringComparer.Ordinal).ThenBy(i => i.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("section", item.Section);
            writer.WriteString("key", item.Key);
            writer.WriteString("change", item.Change);
            writer.WriteBoolean("changedSinceInstall", item.ChangedSinceInstall);
            writer.WriteString("outcome", item.Outcome);
            writer.WriteBoolean("needsResolution", item.NeedsResolution);
            if (item.Resolution is not null)
            {
                writer.WriteString("resolution", item.Resolution);
            }

            writer.WriteString("summary", item.Summary);
            WriteStrings(writer, "details", item.Details);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>Written only when a step is listed, so the token of a plan without steps is what it always was.</summary>
    private static void WriteDataSteps(Utf8JsonWriter writer, IReadOnlyCollection<UpgradeDataStep>? steps)
    {
        if (steps is not { Count: > 0 })
        {
            return;
        }

        writer.WriteStartArray("dataSteps");
        foreach (var step in steps)
        {
            writer.WriteStartObject();
            writer.WriteString("id", step.Id);
            writer.WriteString("kind", step.Kind);
            writer.WriteString("type", step.Type);
            writer.WriteString("from", step.From ?? string.Empty);
            writer.WriteString("to", step.To ?? string.Empty);
            writer.WriteString("field", step.Field ?? string.Empty);
            if (step.Fields is { Count: > 0 })
            {
                WriteStrings(writer, "fields", step.Fields);
            }

            writer.WriteNumber("entries", step.Entries);
            writer.WriteNumber("skipped", step.Skipped);
            writer.WriteNumber("total", step.Total);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, IEnumerable<string> values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }
}
