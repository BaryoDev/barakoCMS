using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.GradeRunner;
using Xunit;

namespace PhSchool.Rules.Tests.Grading;

public class GradeRunnerTests
{
    private static readonly string[] Operations =
    [
        "weights", "componentPercentage", "initialGrade", "transmute", "termGrade", "finalGrade", "compositeGrade", "generalAverage",
        "descriptor", "remedial", "promotion", "award", "absence", "calendarFacts", "gradingMode", "missingScore",
    ];

    private static JsonNode Run(string @case) =>
        JsonNode.Parse(GradeCases.Run($$"""{ "cases": [ {{@case}} ] }"""))!["results"]!.AsArray().Should().ContainSingle().Which!;

    private static JsonNode Output(string @case)
    {
        JsonNode result = Run(@case);
        result["ok"]!.GetValue<bool>().Should().BeTrue(result["error"]?.ToString());
        return result["output"]!;
    }

    private static string Error(string @case)
    {
        JsonNode result = Run(@case);
        result["ok"]!.GetValue<bool>().Should().BeFalse();
        result["output"].Should().BeNull();
        return result["error"]!.ToString();
    }

    [Fact]
    public void Every_example_of_the_readme_gives_the_output_it_shows()
    {
        string readme = File.ReadAllText(Path.Combine(GradingDocsTests.SolutionFolder(), "tools", "PhSchool.GradeRunner", "README.md"));
        List<string> blocks = [.. Regex.Matches(readme, "```json\n(.*?)```", RegexOptions.Singleline).Select(match => match.Groups[1].Value)];

        blocks.Should().HaveCount(Operations.Length * 2);
        List<string> shown = [];
        for (int i = 0; i < blocks.Count; i += 2)
        {
            shown.Add(JsonNode.Parse(blocks[i])!["operation"]!.ToString());
            JsonNode output = Output(blocks[i]);
            foreach ((string field, JsonNode? expected) in JsonNode.Parse(blocks[i + 1])!.AsObject())
            {
                output.AsObject().ContainsKey(field).Should().BeTrue($"{shown[^1]} shows {field}");
                Same(output[field], expected).Should().BeTrue($"{shown[^1]}.{field} is {output[field]?.ToJsonString()}, not {expected?.ToJsonString()}");
            }
        }

        shown.Should().BeEquivalentTo(Operations);
    }

    /// <summary>Compares numbers by value, because 81.20 and 81.2 are the same grade.</summary>
    private static bool Same(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (null, null) => true,
        (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(pair => Same(pair.First, pair.Second)),
        (JsonObject x, JsonObject y) => y.All(field => x.ContainsKey(field.Key) && Same(x[field.Key], field.Value)),
        (JsonValue x, JsonValue y) when x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number =>
            decimal.Parse(x.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture)
                == decimal.Parse(y.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture),
        _ => JsonNode.DeepEquals(a, b),
    };

    [Theory]
    [InlineData("""{ "id": 1, "operation": "guess", "schoolYear": 2027, "gradeLevel": 7 }""", "no operation 'guess'")]
    [InlineData("""{ "id": 1, "schoolYear": 2027 }""", "needs 'operation'")]
    [InlineData("""{ "operation": "gradingMode", "schoolYear": 2030, "gradeLevel": 7 }""", "2030-2031")]
    [InlineData("""{ "operation": "gradingMode", "schoolYear": "2027-2029", "gradeLevel": 7 }""", "not a school year")]
    [InlineData("""{ "operation": "gradingMode", "schoolYear": 2027, "gradeLevel": 13 }""", "0 (kindergarten) to 12")]
    [InlineData("""{ "operation": "gradingMode", "schoolYear": 2027 }""", "needs 'gradeLevel'")]
    [InlineData("""{ "operation": "termGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "initialGrade": "80" } }""", "must be a number")]
    [InlineData("""{ "operation": "termGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "initialGrade": 1e500 } }""", "must be a number")]
    [InlineData("""{ "operation": "termGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "initialGrade": 80, "inital": 3 } }""", "inital")]
    [InlineData("""{ "operation": "finalGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "termGrades": [80, 80, 180] } }""", "0 to 100")]
    [InlineData("""{ "operation": "finalGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "termGrades": "80" } }""", "must be a list")]
    [InlineData("""{ "operation": "weights", "schoolYear": 2027, "gradeLevel": 11, "input": { "learningArea": "Pottery" } }""", "Give 'group'")]
    [InlineData("""{ "operation": "weights", "schoolYear": 2027, "gradeLevel": 1, "input": { "learningArea": "Science" } }""", "descriptors")]
    [InlineData("""{ "operation": "gradingMode", "schoolYear": 2027, "gradeLevel": 7, "gradeLevel": 8 }""", "twice")]
    [InlineData("17", "must be an object")]
    [InlineData("null", "must be an object")]
    public void Bad_input_gets_a_message(string @case, string expected) => Error(@case).Should().Contain(expected);

    [Fact]
    public void One_bad_case_does_not_stop_the_next_one()
    {
        JsonArray results = JsonNode.Parse(GradeCases.Run("""
            { "cases": [
              { "id": "bad", "operation": "transmute", "schoolYear": 2026, "gradeLevel": 6, "input": { "initialGrade": 170 } },
              { "id": { "row": 2 }, "operation": "transmute", "schoolYear": "SY 2026-27", "gradeLevel": "6", "input": { "initialGrade": 70 } },
              { "id": 3, "operation": "transmute", "schoolYear": "2026-27", "gradeLevel": 6, "input": { "initialGrade": 70 } }
            ] }
            """))!["results"]!.AsArray();

        results.Should().HaveCount(3);
        results[0]!["ok"]!.GetValue<bool>().Should().BeFalse();
        results[1]!["id"]!["row"]!.GetValue<int>().Should().Be(2);
        results[2]!["output"]!["termGrade"]!.GetValue<int>().Should().Be(75);
    }

    [Fact]
    public void A_file_without_cases_is_refused()
    {
        FluentActions.Invoking(() => GradeCases.Run("[]")).Should().Throw<InputException>();
        FluentActions.Invoking(() => GradeCases.Run("{ nope")).Should().Throw<JsonException>();
    }

    [Fact]
    public void A_blank_score_is_held_and_not_zero()
    {
        JsonNode output = Output("""
            { "operation": "termGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "group": "academic",
              "writtenWorks": [ { "score": null, "highest": 10 } ], "performanceTasks": [ { "score": 9, "highest": 10 } ],
              "firstSummative": { "score": 9, "highest": 10 }, "secondSummative": { "score": 9, "highest": 10 }, "termExam": { "score": 9, "highest": 10 } } }
            """);

        output["state"]!.ToString().Should().Be("held");
        output["termGrade"].Should().BeNull();
        output["reasons"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public void Term_grades_with_decimals_are_rounded_before_they_are_averaged()
    {
        JsonNode output = Output("""{ "operation": "finalGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "termGrades": [80.4, 80.4, 81.4] } }""");

        output["finalGrade"]!.GetValue<int>().Should().Be(80);
        output["notes"]!.AsArray().Should().HaveCount(3);
    }

    [Fact]
    public void The_settings_and_the_approval_of_a_school_are_used()
    {
        const string Start = """{ "operation": "termGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "initialGrade": 74.5 } """;

        Output(Start + "}")["termGrade"]!.GetValue<int>().Should().Be(75);
        Output(Start + """, "settings": { "halfRounding": "down" } }""")["termGrade"]!.GetValue<int>().Should().Be(74);
        Error(Start + """, "adoption": { "kind": "modified" } }""").Should().Contain("approval");
        Error(Start + """, "adoption": { "kind": "notAdopted" } }""").Should().Contain("not adopted");
        Error(Start + """, "approvedChanges": { "passMark": 80 } }""").Should().Contain("Regional Office");
    }

    [Fact]
    public void Retention_of_a_descriptive_grade_is_never_worked_out()
    {
        Output("""{ "operation": "promotion", "schoolYear": 2027, "gradeLevel": "K" }""")["outcome"]!.ToString().Should().Be("schoolDecides");
        Output("""{ "operation": "promotion", "schoolYear": 2027, "gradeLevel": 1, "input": { "decision": { "retain": true } } }""")["outcome"].Should().BeNull();
    }

    [Fact]
    public void Examinations_and_parts_can_be_asked_for_on_their_own()
    {
        Output("""
            { "operation": "componentPercentage", "schoolYear": 2027, "gradeLevel": 7, "input": { "component": "examinations", "learningArea": "English",
              "firstSummative": { "score": 20, "highest": 20 }, "secondSummative": { "score": 0, "highest": 20 }, "termExam": { "score": 25, "highest": 50 } } }
            """)["percentage"]!.GetValue<decimal>().Should().Be(50);
        Output("""
            { "operation": "compositeGrade", "schoolYear": 2027, "gradeLevel": 7,
              "input": { "parts": [ { "name": "Music and Arts", "finalGrade": 74 }, { "name": "PE and Health", "finalGrade": 75 } ] } }
            """)["finalGrade"]!.GetValue<int>().Should().Be(75);
    }
}
