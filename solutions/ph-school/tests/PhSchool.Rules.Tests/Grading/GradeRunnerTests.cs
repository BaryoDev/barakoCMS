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

    internal static JsonNode Run(string @case) =>
        JsonNode.Parse(GradeCases.Run($$"""{ "cases": [ {{@case}} ] }"""))!["results"]!.AsArray().Should().ContainSingle().Which!;

    internal static JsonNode Output(string @case)
    {
        JsonNode result = Run(@case);
        result["ok"]!.GetValue<bool>().Should().BeTrue(result["error"]?.ToString());
        return result["output"]!;
    }

    internal static string Error(string @case)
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

    [Theory]
    [InlineData("English", 5, "academic")]
    [InlineData("GMRC/Values Education", 5, "academic")]
    [InlineData("GMRC / Values Education", 5, "academic")]
    [InlineData("EPP/TLE", 7, "eppTle")]
    [InlineData("Core subjects", 11, "shsCore")]
    [InlineData("other Academic electives", 11, "shsAcademicElective")]
    [InlineData("Arts, Sports, Health and Wellness electives", 11, "shsArtsSportsHealth")]
    [InlineData("TechPro electives", 11, "shsTechPro")]
    [InlineData("Research electives", 11, "shsResearchDesign")]
    [InlineData("Design and Innovation", 12, "shsResearchDesign")]
    public void A_name_the_weight_tables_print_finds_its_row(string name, int grade, string group) =>
        Output($$"""{ "operation": "weights", "schoolYear": 2027, "gradeLevel": {{grade}}, "input": { "learningArea": "{{name}}" } }""")["group"]!
            .ToString().Should().Be(group);

    [Fact]
    public void An_examination_a_group_does_not_have_is_null_and_not_zero()
    {
        JsonNode Row(string group) =>
            Output($$"""{ "operation": "weights", "schoolYear": 2027, "gradeLevel": 12, "input": { "group": "{{group}}" } }""");

        foreach (string group in new[] { "shsResearchDesign", "shsWorkImmersion" })
        {
            JsonNode none = Row(group);
            none.AsObject().Select(field => field.Key).Should().Contain(["examinations", "examSplit"]);
            none["examinations"].Should().BeNull();
            none["examSplit"].Should().BeNull();
        }

        JsonNode split = Row("shsFieldArtsCreative")["examSplit"]!;
        split["firstSummative"].Should().BeNull();
        split["secondSummative"].Should().BeNull();
        split["termExam"]!.GetValue<int>().Should().Be(100);
    }

    [Fact]
    public void An_average_can_start_from_a_sum_and_a_count()
    {
        JsonNode final = Output("""{ "operation": "finalGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "sum": 223, "count": 3 } }""");
        final["finalGrade"]!.GetValue<int>().Should().Be(74);
        final["beforeRounding"]!.GetValue<decimal>().Should().Be(74.3333333333m);
        final["meanExact"]!.ToString().Should().Be("223/3");
        final["termsAveraged"]!.AsArray().Should().HaveCount(3);

        JsonNode partYear = Output("""{ "operation": "finalGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "sum": 149, "count": 2 } }""");
        partYear["finalGrade"]!.GetValue<int>().Should().Be(75);
        partYear["beforeRounding"]!.GetValue<decimal>().Should().Be(74.5m);
        partYear["couldDiffer"]!.GetValue<bool>().Should().BeTrue();
        partYear["termsAveraged"].Should().BeNull();

        JsonNode general = Output("""{ "operation": "generalAverage", "schoolYear": 2027, "gradeLevel": 7, "input": { "sum": 683, "count": 8 } }""");
        general["generalAverage"]!.GetValue<int>().Should().Be(85);
        general["beforeRounding"]!.GetValue<decimal>().Should().Be(85.375m);
    }

    [Fact]
    public void A_sum_without_units_holds_the_general_average_of_senior_high()
    {
        JsonNode output = Output("""{ "operation": "generalAverage", "schoolYear": 2027, "gradeLevel": 11, "input": { "sum": 683, "count": 8 } }""");

        output["state"]!.ToString().Should().Be("held");
        output["generalAverage"].Should().BeNull();
        output["reasons"]!.AsArray().Should().ContainSingle().Which!.ToString().Should().Contain("units");
    }

    [Theory]
    [InlineData("finalGrade", 7, """ "sum": 240 """, "needs 'count'")]
    [InlineData("finalGrade", 7, """ "count": 3 """, "needs 'sum'")]
    [InlineData("finalGrade", 7, """ "sum": 240, "count": 3, "termGrades": [80, 80, 80] """, "not both")]
    [InlineData("finalGrade", 7, """ "sum": 240.5, "count": 3 """, "whole number")]
    [InlineData("finalGrade", 7, """ "sum": 320, "count": 4 """, "1 to 3")]
    [InlineData("finalGrade", 7, """ "sum": 301, "count": 3 """, "0 to 300")]
    [InlineData("finalGrade", 7, """ "sum": 150, "count": 3 """, "one by one")]
    [InlineData("finalGrade", 1, """ "sum": 240, "count": 3 """, "never averaged")]
    [InlineData("generalAverage", 7, """ "sum": 0, "count": 0 """, "1 or more")]
    [InlineData("generalAverage", 7, """ "sum": 801, "count": 8 """, "0 to 800")]
    [InlineData("generalAverage", 1, """ "sum": 640, "count": 8 """, "no general average")]
    [InlineData("generalAverage", 7, """ "sum": 80, "count": 1, "learningAreas": [ { "name": "English", "finalGrade": 80 } ] """, "not both")]
    public void A_sum_that_cannot_be_right_is_refused(string operation, int grade, string input, string expected) =>
        Error($$"""{ "operation": "{{operation}}", "schoolYear": 2027, "gradeLevel": {{grade}}, "input": { {{input}} } }""").Should().Contain(expected);

    [Fact]
    public void Only_the_end_of_the_end_of_term_block_is_dated()
    {
        JsonNode output = Output("""{ "operation": "calendarFacts", "schoolYear": 2026, "input": { "part": "endOfTermBlock" } }""");

        JsonArray blocks = output["endOfTermBlocks"]!.AsArray();
        blocks.Should().HaveCount(3);
        blocks.Select(block => block!["last"]!.ToString()).Should().Equal("2026-09-15", "2026-12-18", "2027-04-08");
        blocks.Should().OnlyContain(block => block!["first"] == null);
        output["fewestDays"]!.GetValue<int>().Should().Be(8);
        output["mostDays"]!.GetValue<int>().Should().Be(10);
    }

    [Theory]
    [InlineData(2026, "openingBlock")]
    [InlineData(2026, "instructionalBlock")]
    [InlineData(2026, "breakDates")]
    [InlineData(2026, "classDaysByMonth")]
    [InlineData(2027, "endOfTermBlock")]
    public void A_part_of_the_calendar_no_source_gives_is_not_known(int year, string part) =>
        Error($$"""{ "operation": "calendarFacts", "schoolYear": {{year}}, "input": { "part": "{{part}}" } }""").Should().Contain("not known");
}
