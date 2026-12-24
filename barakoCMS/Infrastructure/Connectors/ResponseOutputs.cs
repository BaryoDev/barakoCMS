using System.Globalization;
using System.Text.Json;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Connectors;

/// <summary>One step of an output path: a property name, or an array index.</summary>
internal readonly record struct OutputPathSegment(string? Name, int? Index);

/// <summary>
/// The path an operator writes to say where in a response an output lives, such as
/// <c>$.choices[0].message.content</c>.
/// </summary>
/// <remarks>
/// A plain path and nothing more: property names and array indexes, each step reaching at most one
/// value. No wildcard, recursive descent, slice or filter, so a path cannot be written to sweep up
/// more of a third party's response than the operator named. The leading <c>$</c> is optional, so
/// the dotted form <c>SuccessJsonPath</c> uses is accepted too.
/// </remarks>
internal static class OutputPath
{
    internal const int MaxLength = 200;
    internal const int MaxSegments = 12;
    private const int MaxIndexDigits = 4;
    private const int MaxNameLength = 64;

    internal static bool TryParse(string? path, out IReadOnlyList<OutputPathSegment> segments, out string? error)
    {
        segments = [];

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "The path is empty.";
            return false;
        }

        if (path.Length > MaxLength)
        {
            error = $"The path is longer than {MaxLength} characters.";
            return false;
        }

        var found = new List<OutputPathSegment>();
        var rooted = path.StartsWith('$');
        var at = rooted ? 1 : 0;
        var first = !rooted;

        while (at < path.Length)
        {
            if (found.Count >= MaxSegments)
            {
                error = $"The path has more than {MaxSegments} steps.";
                return false;
            }

            var c = path[at];

            var step = c == '['
                ? TryParseIndex(path, ref at, found, out error)
                : TryParseName(path, ref at, first, found, out error);

            if (!step)
            {
                return false;
            }

            first = false;
        }

        if (found.Count == 0)
        {
            error = "The path names no value.";
            return false;
        }

        segments = found;
        error = null;
        return true;
    }

    private static bool TryParseIndex(string path, ref int at, List<OutputPathSegment> found, out string? error)
    {
        var close = path.IndexOf(']', at);
        var digits = close < 0 ? string.Empty : path[(at + 1)..close];

        if (digits.Length is 0 or > MaxIndexDigits || !digits.All(char.IsAsciiDigit))
        {
            error = "A [ ] step must hold an array position such as [0].";
            return false;
        }

        found.Add(new OutputPathSegment(null, int.Parse(digits, CultureInfo.InvariantCulture)));
        at = close + 1;
        error = null;
        return true;
    }

    private static bool TryParseName(string path, ref int at, bool first, List<OutputPathSegment> found, out string? error)
    {
        if (path[at] == '.')
        {
            at++;
        }
        else if (!first)
        {
            error = "Steps are separated by a dot.";
            return false;
        }

        var start = at;
        while (at < path.Length && IsNameChar(path[at])) at++;

        if (at == start || at - start > MaxNameLength)
        {
            error = $"A step must be a property name of 1 to {MaxNameLength} letters, digits, underscores or hyphens.";
            return false;
        }

        found.Add(new OutputPathSegment(path[start..at], null));
        error = null;
        return true;
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';
}

/// <summary>What of a response a Request step keeps, taken from its definition.</summary>
internal sealed record ResponseCapture(
    IReadOnlyDictionary<string, string> Paths, MissingOutputRule Missing, int MaxValueLength)
{
    /// <summary>Set on a polling wait's call: the state is read first, and it decides whether the outputs are.</summary>
    internal PollStatusRead? Status { get; init; }

    /// <summary>Null when the definition declares no outputs.</summary>
    internal static ResponseCapture? From(RequestDefinition definition) =>
        definition.Outputs is { Count: > 0 }
            ? new ResponseCapture(
                definition.Outputs,
                definition.MissingOutput,
                definition.MaxOutputLength > 0 ? definition.MaxOutputLength : RequestDefinition.DefaultMaxOutputLength)
            : null;
}

/// <summary>
/// The state a polling <c>Wait</c> step reads from a response, returned as the output
/// <see cref="Name"/>. The request's own outputs are read only when the state says the job is done,
/// since a job still running has none of them yet.
/// </summary>
/// <param name="path">Where the state is, as an output path.</param>
/// <param name="isDone">Whether a state is one the job finished successfully in.</param>
internal sealed class PollStatusRead(string path, Func<string, bool> isDone)
{
    /// <summary>The output the state is returned under. A request a poll sends may not declare it.</summary>
    internal const string Name = "status";

    /// <summary>The longest state read. Anything longer is not a state.</summary>
    internal const int MaxLength = 200;

    public string Path { get; } = path;

    public bool IsDone(string state) => isDone(state);

    /// <summary>Why no state could be read from the answer, or null.</summary>
    public WorkflowPollOutcome? Unread { get; set; }
}

/// <summary>Reads the values a Request step keeps out of a provider's response.</summary>
/// <remarks>
/// The response is untrusted third-party data. Only the declared paths are read. A value that is
/// missing (under the Fail rule), longer than the cap, or equal to something the request sent as a
/// credential fails the step with a message that names the output and never quotes the body.
/// </remarks>
internal static class ResponseOutputs
{
    /// <summary>The most of a response that is read to find outputs.</summary>
    internal const int MaxBodyBytes = 256 * 1024;

    private const int MaxDepth = 32;

    /// <summary>
    /// The shortest credential looked for in an output. A one or two character secret is a substring
    /// of nearly any value and would fail every output.
    /// </summary>
    internal const int MinSecretLength = 6;

    internal static (Dictionary<string, string>? Outputs, string? Error) Extract(
        string? body, ResponseCapture capture, IReadOnlyCollection<string> secrets)
    {
        if (capture.Status is { } status)
        {
            return ExtractPolled(body, capture, status, secrets);
        }

        JsonDocument doc;

        try
        {
            doc = Parse(body);
        }
        catch (JsonException)
        {
            return (null, "The response was not JSON, so the request's outputs could not be read.");
        }

        using (doc)
        {
            var outputs = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (name, path) in capture.Paths)
            {
                if (!OutputPath.TryParse(path, out var segments, out var pathError))
                {
                    return (null, $"Output '{name}' has a path that cannot be read: {pathError}");
                }

                var node = Read(doc.RootElement, segments);

                if (node is null)
                {
                    if (capture.Missing == MissingOutputRule.Empty)
                    {
                        outputs[name] = string.Empty;
                        continue;
                    }

                    return (null, $"Output '{name}' was not found at {path} in the response.");
                }

                var value = node.Value.ValueKind == JsonValueKind.String ? node.Value.GetString()! : node.Value.GetRawText();

                if (value.Length > capture.MaxValueLength)
                {
                    return (null, $"Output '{name}' is {value.Length} characters, longer than the cap of {capture.MaxValueLength}. It was not kept.");
                }

                if (HoldsSecret(node.Value, secrets))
                {
                    return (null, $"Output '{name}' holds a value the request sent as a credential. It was not kept.");
                }

                outputs[name] = value;
            }

            return (outputs, null);
        }
    }

    private static JsonDocument Parse(string? body) =>
        JsonDocument.Parse(body ?? string.Empty, new JsonDocumentOptions { MaxDepth = MaxDepth });

    /// <summary>The state, and once it is a done one the request's outputs beside it.</summary>
    private static (Dictionary<string, string>? Outputs, string? Error) ExtractPolled(
        string? body, ResponseCapture capture, PollStatusRead status, IReadOnlyCollection<string> secrets)
    {
        var state = ReadState(body, status, secrets);
        if (state is null)
        {
            return (null, "The state of the job could not be read from the response.");
        }

        var (outputs, error) = status.IsDone(state)
            ? Extract(body, capture with { Status = null }, secrets)
            : (new Dictionary<string, string>(StringComparer.Ordinal), null);

        if (outputs is not null)
        {
            outputs[PollStatusRead.Name] = state;
        }

        return (outputs, error);
    }

    /// <summary>The state as text, or null with <see cref="PollStatusRead.Unread"/> saying why.</summary>
    private static string? ReadState(string? body, PollStatusRead status, IReadOnlyCollection<string> secrets)
    {
        try
        {
            using var doc = Parse(body);

            var node = OutputPath.TryParse(status.Path, out var segments, out _) ? Read(doc.RootElement, segments) : null;
            var state = node switch
            {
                { ValueKind: JsonValueKind.String } text => text.GetString(),
                { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } scalar => scalar.GetRawText(),
                _ => null,
            };

            if (state is not null && state.Length <= PollStatusRead.MaxLength && !HoldsSecret(node!.Value, secrets))
            {
                return state;
            }

            status.Unread = WorkflowPollOutcome.NoStatus;
        }
        catch (JsonException)
        {
            status.Unread = WorkflowPollOutcome.NotJson;
        }

        return null;
    }

    /// <summary>
    /// Whether any string in the value, decoded, contains a credential the request sent. Exact
    /// copies only: a provider that changes the credential's case or encoding is not caught.
    /// </summary>
    private static bool HoldsSecret(JsonElement node, IReadOnlyCollection<string> secrets)
    {
        var candidates = secrets.Where(secret => secret.Length >= MinSecretLength).ToList();
        return candidates.Count > 0 && Holds(node, candidates);
    }

    private static bool Holds(JsonElement node, List<string> secrets)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                var text = node.GetString()!;
                return secrets.Any(secret => text.Contains(secret, StringComparison.Ordinal));
            case JsonValueKind.Number:
                var number = node.GetRawText();
                return secrets.Any(secret => number.Contains(secret, StringComparison.Ordinal));
            case JsonValueKind.Array:
                return node.EnumerateArray().Any(item => Holds(item, secrets));
            case JsonValueKind.Object:
                return node.EnumerateObject().Any(property =>
                    secrets.Any(secret => property.Name.Contains(secret, StringComparison.Ordinal))
                    || Holds(property.Value, secrets));
            default:
                return false;
        }
    }

    private static JsonElement? Read(JsonElement root, IReadOnlyList<OutputPathSegment> segments)
    {
        var node = root;

        foreach (var segment in segments)
        {
            if (segment.Name is { } name)
            {
                if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out node)) return null;
            }
            else
            {
                var index = segment.Index!.Value;
                if (node.ValueKind != JsonValueKind.Array || index >= node.GetArrayLength()) return null;
                node = node[index];
            }
        }

        return node.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : node;
    }
}
