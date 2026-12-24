using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhSchool.GradeRunner;

/// <summary>Runs a file of cases. One bad case never stops the others.</summary>
public static class GradeCases
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <exception cref="JsonException">The file is not JSON.</exception>
    /// <exception cref="InputException">The file has no list of cases.</exception>
    public static string Run(string json)
    {
        using JsonDocument file = JsonDocument.Parse(json);
        if (file.RootElement.ValueKind != JsonValueKind.Object
            || !file.RootElement.TryGetProperty("cases", out JsonElement cases)
            || cases.ValueKind != JsonValueKind.Array)
        {
            throw new InputException("The file must be an object with a list named 'cases'.");
        }

        JsonArray results = new([.. cases.EnumerateArray().Select(RunOne)]);
        return new JsonObject { ["results"] = results }.ToJsonString(Indented);
    }

    private static JsonNode? RunOne(JsonElement element)
    {
        JsonObject result = new() { ["id"] = IdOf(element), ["ok"] = false, ["output"] = null, ["error"] = null };
        try
        {
            result["output"] = Operations.Run(new CaseInput(element, "case"));
            result["ok"] = true;
        }
        catch (InputException error)
        {
            result["error"] = error.Message;
        }
        catch (Exception error) when (error is OverflowException or ArgumentException or InvalidOperationException)
        {
            result["error"] = "The input could not be used: " + error.Message;
        }

        return result;
    }

    private static JsonNode? IdOf(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out JsonElement id)
            ? JsonNode.Parse(id.GetRawText())
            : null;
}
