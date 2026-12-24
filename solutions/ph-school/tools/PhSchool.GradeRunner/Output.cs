using System.Text.Json.Nodes;
using PhSchool.Rules;
using PhSchool.Rules.Grading;

namespace PhSchool.GradeRunner;

internal static class Output
{
    public static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    public static string Word<TValue>(TValue value)
        where TValue : struct, Enum => Camel(value.ToString());

    public static JsonArray Texts(IEnumerable<string> texts) => new([.. texts.Select(text => (JsonNode?)JsonValue.Create(text))]);

    public static JsonArray List<T>(IEnumerable<T> items, Func<T, JsonNode?> write) => new([.. items.Select(write)]);

    /// <summary>Two decimals, for reading. The exact fraction stands beside it.</summary>
    public static decimal? Shown(ExactNumber? value) => value?.ToDecimal(2);

    /// <summary>An average before it became a whole grade, to ten decimals. The exact fraction stands beside it.</summary>
    public static decimal BeforeRounding(ExactNumber value) => value.ToDecimal(10);

    public static JsonArray Assumptions(IEnumerable<AssumptionInForce> assumptions) => List(
        assumptions, a => new JsonObject { ["key"] = a.Key, ["question"] = a.Question });

    public static JsonArray Readings(IEnumerable<OtherReading> readings) => List(
        readings, r =>
        {
            JsonObject written = new() { ["key"] = r.Key, ["choice"] = r.Choice, ["grade"] = r.Grade };
            if (r.Passed is bool passed)
            {
                written["passed"] = passed;
            }

            return written;
        });

    /// <summary>What another answer to an open question gives, and which questions are open.</summary>
    public static void AddDoubts(JsonObject output, Doubts doubts)
    {
        output["couldDiffer"] = doubts.OtherReadings.Count > 0;
        output["otherReadings"] = Readings(doubts.OtherReadings);
        output["assumptions"] = Assumptions(doubts.Assumptions);
    }

    public static JsonObject Source(RuleSource source) => new()
    {
        ["instrument"] = source.Instrument,
        ["paragraph"] = source.Paragraph,
        ["status"] = Word(source.Status),
        ["url"] = source.Url,
    };

    public static JsonObject Held(string field, IReadOnlyList<string> reasons) => new()
    {
        ["state"] = "held",
        ["reasons"] = Texts(reasons),
        [field] = null,
    };

    /// <summary>
    /// A refusal ends the case. A held answer is an output with a null in the field that was asked for.
    /// </summary>
    public static JsonObject Of<T>(Answer<T> answer, string field, Func<T, JsonObject> write)
        where T : class
    {
        switch (answer.State)
        {
            case AnswerState.Refused:
                throw new InputException(string.Join(" ", answer.Reasons));
            case AnswerState.Held:
                return Held(field, answer.Reasons);
            default:
                JsonObject written = write(answer.Value);
                written.Insert(0, "state", "given");
                return written;
        }
    }

    public static JsonObject Component(ComponentStep step) => new()
    {
        ["component"] = Word(step.Component),
        ["weight"] = step.Weight,
        ["rawTotal"] = step.RawTotal,
        ["highestTotal"] = step.HighestTotal,
        ["percentage"] = Shown(step.Percentage),
        ["percentageExact"] = step.Percentage?.ToString(),
        ["weightedScore"] = Shown(step.WeightedScore),
        ["weightedScoreExact"] = step.WeightedScore?.ToString(),
        ["examinations"] = step.ExamParts.Count == 0 ? null : List(step.ExamParts, part => new JsonObject
        {
            ["name"] = part.Name,
            ["percent"] = part.Percent,
            ["percentage"] = Shown(part.Percentage),
            ["percentageExact"] = part.Percentage?.ToString(),
        }),
    };
}
