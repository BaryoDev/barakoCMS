using System.Text.Json.Nodes;
using FluentAssertions;
using PhSchool.Rules.Grading;
using Xunit;
using static PhSchool.Rules.Tests.Grading.GradeRunnerTests;

namespace PhSchool.Rules.Tests.Grading;

/// <summary>An open question that could change a grade must stay visible in every result built on that grade.</summary>
public class GradeDoubtTests
{
    private static JsonNode Of(string operation, string input, int grade = 7, string more = "") =>
        Output($$"""{ "operation": "{{operation}}", "schoolYear": 2027, "gradeLevel": {{grade}}, "input": { {{input}} } {{more}} }""");

    private static string Refused(string operation, string input, int grade = 7) =>
        Error($$"""{ "operation": "{{operation}}", "schoolYear": 2027, "gradeLevel": {{grade}}, "input": { {{input}} } }""");

    private static JsonNode? Reading(JsonNode output, string key) =>
        output["otherReadings"]!.AsArray().FirstOrDefault(reading => reading!["key"]!.ToString() == key);

    private static IEnumerable<string> Keys(JsonNode output) =>
        output["assumptions"]!.AsArray().Select(assumption => assumption!["key"]!.ToString());

    private const string FlooredParts =
        """ "parts": [ { "name": "Music and Arts", "termGrades": [50, 50, 50] }, { "name": "PE and Health", "termGrades": [90, 90, 90] } ] """;

    [Fact]
    public void An_area_that_passes_only_because_of_the_lowest_grade_says_so()
    {
        JsonNode output = Of("compositeGrade", FlooredParts);

        output["finalGrade"]!.GetValue<int>().Should().Be(75);
        output["passed"]!.GetValue<bool>().Should().BeTrue();
        output["finalGradeWithoutFloor"]!.GetValue<int>().Should().Be(70);
        output["passedWithoutFloor"]!.GetValue<bool>().Should().BeFalse();
        output["couldDiffer"]!.GetValue<bool>().Should().BeTrue();
        JsonNode reading = Reading(output, "reportCard.minimumGrade")!;
        reading["grade"]!.GetValue<int>().Should().Be(70);
        reading["passed"]!.GetValue<bool>().Should().BeFalse();
        Keys(output).Should().Contain(["reportCard.minimumGrade", "reportCard.minimumGradePlace", "mapeh.parts", "mapeh.order"]);
    }

    [Fact]
    public void Marks_that_come_without_their_doubts_still_show_the_floor()
    {
        CompositeResult result = CompositeGrading.Compute(
            GradingSamples.Policy(), "MAPEH", [new("Music and Arts", GradingSamples.Marks(60, 80, 80)), new("PE and Health", [new(1, 60, BeforeFloor: 40), new(2, 90), new(3, 90)])]).Value;

        result.Final.Value.Assumptions.Select(assumption => assumption.Key).Should().Contain(["reportCard.minimumGrade", "reportCard.minimumGradePlace"]);
        result.Terms[0].Should().Match<TermMark>(term => term.Grade == 60 && term.BeforeFloor == 50 && term.FloorUsed);
    }

    [Fact]
    public void A_composite_of_a_part_year_says_that_is_an_assumption() =>
        Keys(Of("compositeGrade", """
            "termsTaught": [1, 2], "parts": [ { "name": "Music and Arts", "termGrades": [80, 80] }, { "name": "PE and Health", "termGrades": [90, 90] } ]
            """)).Should().Contain("finalGrade.partYearSubject");

    [Fact]
    public void Parts_with_a_final_grade_below_the_lowest_one_show_both_readings()
    {
        JsonNode output = Of("compositeGrade", """ "parts": [ { "name": "Music and Arts", "finalGrade": 50 }, { "name": "PE and Health", "finalGrade": 90 } ] """);

        output["finalGrade"]!.GetValue<int>().Should().Be(70);
        Reading(output, "reportCard.minimumGradePlace")!["grade"]!.GetValue<int>().Should().Be(75);
    }

    [Theory]
    [InlineData("finalGrade")]
    [InlineData("printedCard")]
    [InlineData("nowhere")]
    public void The_place_of_the_lowest_grade_stays_a_question_when_the_school_chose_another_one(string place)
    {
        JsonNode output = Of("finalGrade", """ "termGrades": [40, 85, 90] """, more: $$""", "settings": { "floorPlace": "{{place}}" }""");

        output["finalGrade"]!.GetValue<int>().Should().Be(72);
        JsonNode reading = Reading(output, "reportCard.minimumGradePlace")!;
        reading["grade"]!.GetValue<int>().Should().Be(78);
        reading["passed"]!.GetValue<bool>().Should().BeTrue();
        output["passed"]!.GetValue<bool>().Should().BeFalse();
        Keys(output).Should().Contain("reportCard.minimumGradePlace");
    }

    [Fact]
    public void A_term_grade_below_the_lowest_one_shows_it_when_the_floor_is_placed_later() =>
        Reading(Of("termGrade", """ "initialGrade": 41 """, more: """, "settings": { "floorPlace": "finalGrade" }"""), "reportCard.minimumGradePlace")!["grade"]!
            .GetValue<int>().Should().Be(60);

    [Fact]
    public void The_general_average_shows_what_it_is_without_the_lowest_grade()
    {
        JsonNode output = Of("generalAverage", """
            "learningAreas": [ { "name": "MAPEH", "finalGrade": 75, "finalGradeWithoutFloor": 70 }, { "name": "English", "finalGrade": 75 } ]
            """);

        output["generalAverage"]!.GetValue<int>().Should().Be(75);
        Reading(output, "reportCard.minimumGrade")!["grade"]!.GetValue<int>().Should().Be(73);
        Keys(output).Should().Contain(["reportCard.minimumGrade", "reportCard.minimumGradePlace"]);
        Keys(Of("generalAverage", """ "learningAreas": [ { "name": "A", "finalGrade": 80, "units": 2 } ] """, 11)).Should().Contain("shs.units");
    }

    [Fact]
    public void A_remedial_grade_shows_what_it_is_without_the_lowest_grade()
    {
        JsonNode output = Of("remedial", """ "finalGrade": 60, "finalGradeWithoutFloor": 40, "remedialClassMark": 90 """);

        output["passed"]!.GetValue<bool>().Should().BeTrue();
        output["passDependsOnFloor"]!.GetValue<bool>().Should().BeTrue();
        JsonNode reading = Reading(output, "reportCard.minimumGrade")!;
        reading["grade"]!.GetValue<int>().Should().Be(65);
        reading["passed"]!.GetValue<bool>().Should().BeFalse();
        Reading(Of("remedial", """ "finalGrade": 40, "remedialClassMark": 90 """), "reportCard.minimumGradePlace")!["passed"]!.GetValue<bool>().Should().BeTrue();
        Keys(Of("remedial", """ "finalGrade": 60, "remedialClassMark": 90 """)).Should().Contain("reportCard.minimumGrade", "a printed 60 may have been lower");
        Of("remedial", """ "finalGrade": 74, "remedialClassMark": 80 """)["passDependsOnFloor"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void A_promotion_that_rests_on_the_lowest_grade_shows_the_other_outcome()
    {
        JsonNode output = Of("promotion", """
            "learningAreas": [ { "name": "MAPEH", "finalGrade": 75, "finalGradeWithoutFloor": 70 }, { "name": "English", "finalGrade": 80 } ]
            """);

        output["outcome"]!.ToString().Should().Be("promoted");
        output["dependsOnFloor"]!.GetValue<bool>().Should().BeTrue();
        JsonNode other = output["otherOutcomes"]!.AsArray().Should().ContainSingle().Which!;
        other["key"]!.ToString().Should().Be("reportCard.minimumGrade");
        other["outcome"]!.ToString().Should().Be("summerRemedialClass");

        string three = string.Join(", ", new[] { "A", "B", "C" }.Select(name => $$"""{ "name": "{{name}}", "finalGrade": 75, "finalGradeWithoutFloor": 70 }"""));
        Of("promotion", $""" "learningAreas": [ {three} ] """)["otherOutcomes"]!.AsArray().Should().ContainSingle().Which!["outcome"]!.ToString().Should().Be("retained");
    }

    [Fact]
    public void A_promotion_that_rests_on_rounding_shows_the_other_outcome()
    {
        JsonNode output = Of("promotion", """ "learningAreas": [ { "name": "A", "finalGrade": 74, "remedialClassMark": 75 }, { "name": "B", "finalGrade": 80 } ] """);

        output["outcome"]!.ToString().Should().Be("promoted");
        output["dependsOnRounding"]!.GetValue<bool>().Should().BeTrue();
        output["otherOutcomes"]!.AsArray().Should().Contain(other => other!["outcome"]!.ToString() == "conditionallyPromoted");
        Of("promotion", """ "learningAreas": [ { "name": "A", "finalGrade": 70, "remedialClassMark": 80 } ] """)["dependsOnRounding"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void A_grade_typed_with_an_exact_half_keeps_the_rounding_question()
    {
        JsonNode half = Of("finalGrade", """ "termGrades": [74.5, 74, 75] """);
        half["finalGrade"]!.GetValue<int>().Should().Be(75);
        Reading(half, "rounding.half")!["grade"]!.GetValue<int>().Should().Be(74);

        Of("promotion", """ "learningAreas": [ { "name": "A", "finalGrade": 74.5 } ] """)["dependsOnRounding"]!.GetValue<bool>().Should().BeTrue();
        Of("descriptor", """ "grade": 74.5 """)["couldDiffer"]!.GetValue<bool>().Should().BeTrue();
        Of("descriptor", """ "grade": 84.5 """)["couldDiffer"]!.GetValue<bool>().Should().BeFalse("both whole grades have the same words");
    }

    [Fact]
    public void An_answer_about_halves_holds_at_every_step_and_not_only_at_the_first()
    {
        JsonNode down = Of("finalGrade", """ "termGrades": [78.5, 77], "termsTaught": [1, 2] """);
        down["finalGrade"]!.GetValue<int>().Should().Be(78);
        Reading(down, "rounding.half")!["grade"]!.GetValue<int>().Should().Be(77, "78 and 77 give 77.5, and that half goes down too");

        Of("generalAverage", """ "learningAreas": [ { "name": "A", "finalGrade": 78.5 }, { "name": "B", "finalGrade": 77 } ] """)
            ["otherReadings"]!.AsArray().Should().ContainSingle().Which!["grade"]!.GetValue<int>().Should().Be(77);

        JsonNode even = Of("compositeGrade", """
            "termsTaught": [1, 2], "parts": [ { "name": "Music and Arts", "termGrades": [73, 96] }, { "name": "PE and Health", "termGrades": [72, 75] } ]
            """);
        even["finalGrade"]!.GetValue<int>().Should().Be(80);
        even["otherReadings"]!.AsArray().Where(reading => reading!["key"]!.ToString() == "rounding.half")
            .Select(reading => reading!["grade"]!.GetValue<int>()).Should().Equal([78, 79], "down, and to the even number");
    }

    [Fact]
    public void A_remedial_grade_that_is_not_rounded_shows_both_ways_to_round_it()
    {
        JsonNode output = Of("remedial", """ "finalGrade": 72, "remedialClassMark": 77 """, more: """, "settings": { "remedialGradeIsRounded": false, "halfRounding": "down" }""");

        output["passed"]!.GetValue<bool>().Should().BeFalse();
        output["passDependsOnRounding"]!.GetValue<bool>().Should().BeTrue();
        Reading(Of("remedial", """ "finalGrade": 70, "remedialClassMark": 79 """), "rfg.formula")!["passed"]!.GetValue<bool>().Should().BeFalse("74.5 itself is below 75");
        Reading(Of("remedial", """ "finalGrade": 74.5, "remedialClassMark": 56 """, more: """, "settings": { "halfRounding": "down" }"""), "rounding.half")!["passed"]!
            .GetValue<bool>().Should().BeTrue("75 needs no remedial class");
        Refused("remedial", """ "finalGrade": 74.5, "remedialClassMark": 80 """).Should().Contain("gives 74, which fails");
    }

    [Fact]
    public void Transmute_shows_the_same_questions_as_the_term_grade()
    {
        JsonNode half = Of("transmute", """ "initialGrade": 74.5 """);
        half["couldDiffer"]!.GetValue<bool>().Should().BeTrue();
        Reading(half, "rounding.half")!["grade"]!.GetValue<int>().Should().Be(74);
        Keys(Of("transmute", """ "initialGrade": 41 """)).Should().Contain("reportCard.minimumGradePlace");
    }

    [Fact]
    public void A_component_percentage_names_the_questions_it_was_worked_out_with()
    {
        JsonNode excused = Of("componentPercentage", """ "component": "writtenWorks", "scores": [ { "score": 0, "highest": 20 }, { "status": "excused", "highest": 20 } ] """);
        Keys(excused).Should().Contain(["score.excused", "score.zero"]);

        JsonNode stepwise = Of(
            "componentPercentage", """ "component": "writtenWorks", "scores": [ { "score": 1, "highest": 3 } ] """, more: """, "settings": { "intermediateRounding": "twoDecimals" }""");
        stepwise["percentageExact"]!.ToString().Should().Be("3333/100");
    }

    [Theory]
    [InlineData("89.5", "up", true)]
    [InlineData("89.5", "down", true)]
    [InlineData("89.7", "down", true)]
    [InlineData("90", "down", false)]
    [InlineData("89.4", "down", false)]
    public void An_award_that_rounding_decides_is_flagged_whatever_the_school_chose(string average, string half, bool depends) =>
        Of("award", $""" "generalAverage": {average}, "finalGrades": [90], "hasDerogatoryRecord": false """, more: $$""", "settings": { "halfRounding": "{{half}}" }""")
            ["dependsOnRounding"]!.GetValue<bool>().Should().Be(depends);

    [Theory]
    [InlineData("Music", "Arts", "Physical Education", "Health")]
    [InlineData("music", "P.E.", "Health", "ARTS")]
    [InlineData("Music & Arts", "PE & Health", "English", "Science")]
    public void A_part_never_counts_as_its_own_area(params string[] names)
    {
        string areas = string.Join(", ", names.Select(name => $$"""{ "name": "{{name}}", "finalGrade": 70 }"""));

        Refused("promotion", $""" "learningAreas": [ {areas} ] """).Should().Contain("part of MAPEH");
        Refused("generalAverage", $""" "learningAreas": [ {areas} ] """).Should().Contain("part of MAPEH");
    }

    [Theory]
    [InlineData(7, "Math", "Mathematics")]
    [InlineData(7, "AP", "Araling  Panlipunan")]
    [InlineData(7, "EPP / TLE", "TLE")]
    [InlineData(7, "GMRC", "Good Manners and Right Conduct (GMRC)")]
    [InlineData(11, "Effective Communication", "Mabisang Komunikasyon")]
    [InlineData(11, "Mabisang Komunikasyon/Effective Communication", "effective communication")]
    public void Two_spellings_of_one_area_are_not_two_areas(int grade, string first, string second)
    {
        string areas = $$"""{ "name": "{{first}}", "finalGrade": 70, "units": 1 }, { "name": "{{second}}", "finalGrade": 70, "units": 1 }""";

        Refused("generalAverage", $""" "learningAreas": [ {areas} ] """, grade).Should().Contain(first).And.Contain(second);
        Refused("promotion", $""" "learningAreas": [ {areas.Replace(", \"units\": 1", "", StringComparison.Ordinal)} ] """, grade).Should().Contain("same learning area");
    }

    [Fact]
    public void A_senior_high_subject_called_music_is_a_subject_of_its_own() =>
        Of("generalAverage", """ "learningAreas": [ { "name": "Music", "finalGrade": 80, "units": 1 }, { "name": "Health", "finalGrade": 90, "units": 1 } ] """, 11)
            ["generalAverage"]!.GetValue<int>().Should().Be(85);

    [Theory]
    [InlineData("PE", "Physical Education")]
    [InlineData("Music and Arts", "Music")]
    public void A_part_cannot_be_counted_twice_inside_its_area(string first, string second) =>
        Refused("compositeGrade", $$""" "parts": [ { "name": "{{first}}", "termGrades": [80, 80, 80] }, { "name": "{{second}}", "termGrades": [90, 90, 90] } ] """)
            .Should().Contain("twice");

    [Fact]
    public void Nobody_disappears_from_the_list_of_awardees()
    {
        JsonNode output = Of("award", """
            "award": "academicExcellenceList", "learners": [
              { "name": "Abad", "generalAverage": 95, "finalGrades": [95], "hasDerogatoryRecord": null },
              { "name": "Bunye", "generalAverage": 95, "finalGrades": [95], "hasDerogatoryRecord": false },
              { "name": "Cruz", "generalAverage": 950, "finalGrades": [95], "hasDerogatoryRecord": false },
              { "name": "Diaz", "generalAverage": 95, "finalGrades": [], "hasDerogatoryRecord": false },
              { "name": "Enriquez", "generalAverage": 80, "finalGrades": [80], "hasDerogatoryRecord": false } ]
            """);

        output["awardees"]!.AsArray().Select(name => name!.ToString()).Should().Equal("Bunye");
        JsonArray open = output["notDecided"]!.AsArray();
        open.Select(learner => learner!["name"]!.ToString()).Should().Equal("Abad", "Cruz", "Diaz");
        open[0]!["reason"]!.ToString().Should().Contain("derogatory record");
        open[1]!["reason"]!.ToString().Should().Contain("0 to 100");
        open[2]!["reason"]!.ToString().Should().Contain("final grade");
    }

    [Fact]
    public void The_highest_grade_of_a_batch_waits_for_every_grade()
    {
        JsonNode output = Of("award", """ "award": "learningArea", "learners": [ { "name": "Abad", "finalGrade": 95 }, { "name": "Cruz", "finalGrade": null } ] """);

        output["state"]!.ToString().Should().Be("held");
        output["awardees"].Should().BeNull();
        output["reasons"]!.AsArray().Should().ContainSingle().Which!.ToString().Should().Contain("Cruz");
    }

    [Fact]
    public void Awardees_are_in_filipino_name_order()
    {
        string[] sorted = ["Abad, G", "Álvarez, F", "De la Cruz, H", "Dela Cruz, I", "Nunez, E", "Nuñez, E", "Nzuma, A", "Ñoño, B", "Ocampo, C", "Peña, C", "Perez, D", "Zamora, A"];
        string learners = string.Join(", ", sorted.Reverse().Select(name =>
            $$"""{ "name": "{{name}}", "generalAverage": 95, "finalGrades": [95], "hasDerogatoryRecord": false }"""));

        Of("award", $""" "award": "academicExcellenceList", "learners": [ {learners} ] """)["awardees"]!.AsArray()
            .Select(name => name!.ToString()).Should().Equal(sorted);
    }

    [Fact]
    public void Absences_the_school_head_has_not_decided_keep_a_promotion_from_being_final()
    {
        const string Passed = """ "learningAreas": [ { "name": "A", "finalGrade": 80 }, { "name": "B", "finalGrade": 80 }, { "name": "C", "finalGrade": 80 } ] """;

        JsonNode waiting = Of("promotion", Passed + """, "absence": { "classDays": 200, "daysAbsent": 60 } """);
        waiting["outcome"]!.ToString().Should().Be("promoted");
        waiting["isFinal"]!.GetValue<bool>().Should().BeFalse();
        waiting["reason"]!.ToString().Should().Contain("absen");
        Keys(waiting).Should().Contain("absence.effect");

        JsonNode noCredit = Of("promotion", Passed + """, "absence": { "classDays": 200, "daysAbsent": 60, "decision": { "exempted": false, "reason": "Invented", "decidedOn": "2028-03-01" } } """);
        noCredit["outcome"]!.ToString().Should().Be("retained");
        noCredit["failedAreas"]!.AsArray().Should().HaveCount(3);

        JsonNode exempted = Of("promotion", Passed + """, "absence": { "classDays": 200, "daysAbsent": 60, "decision": { "exempted": true, "reason": "Invented", "document": "Letter", "decidedOn": "2028-03-01" } } """);
        exempted["outcome"]!.ToString().Should().Be("promoted");
        exempted["isFinal"]!.GetValue<bool>().Should().BeTrue();

        Of("promotion", Passed + """, "absence": { "classDays": 200, "daysAbsent": 40 } """)["isFinal"]!.GetValue<bool>().Should().BeTrue();
        Of("promotion", """ "failed": 0, "absence": { "classDays": 200, "daysAbsent": 60 } """)["isFinal"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void Absences_also_wait_for_the_school_head_in_the_early_grades()
    {
        const string Promoted = """ "decision": { "retain": false }, "absence": { "classDays": 200, "daysAbsent": 60 } """;

        JsonNode output = Of("promotion", Promoted, 1);
        output["state"]!.ToString().Should().Be("held");
        output["isFinal"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void No_credit_and_a_recorded_promotion_do_not_go_together_in_the_early_grades()
    {
        JsonNode output = Of("promotion", """
            "decision": { "retain": false },
            "absence": { "classDays": 200, "daysAbsent": 60, "decision": { "exempted": false, "reason": "Invented", "decidedOn": "2028-03-01" } }
            """, 1);

        output["state"]!.ToString().Should().Be("held");
        output["reasons"]!.AsArray().Should().ContainSingle().Which!.ToString().Should().Contain("Check both");
    }

    [Fact]
    public void A_decision_about_absences_that_are_within_the_limit_has_a_warning() =>
        Of("absence", """ "classDays": 200, "daysAbsent": 10, "decision": { "exempted": false, "reason": "Invented", "decidedOn": "2028-03-01" } """)
            ["warnings"]!.AsArray().Should().ContainSingle();

    [Fact]
    public void A_grade_without_the_floor_cannot_be_above_the_grade() =>
        Refused("remedial", """ "finalGrade": 60, "finalGradeWithoutFloor": 61, "remedialClassMark": 90 """).Should().Contain("only raises");

    [Fact]
    public void An_award_that_rests_on_the_lowest_grade_could_differ()
    {
        GradingPolicy policy = GradingSamples.Policy();
        FinalGradeResult raised = FinalGrading.Compute(policy, [.. new[] { 58, 90, 90 }.Select((grade, i) => TermMark.From(i + 1, grade, policy.Numerical!))]).Value;
        FinalGradeResult high = FinalGrading.Compute(policy, GradingSamples.Marks(100, 100, 100)).Value;
        GeneralAverageResult average = GeneralAverages.Compute(policy, [GradedArea.From("English", raised), GradedArea.From("Science", high)]).Value;

        raised.Should().Match<FinalGradeResult>(final => final.Grade == 80 && final.WithoutFloor == 79);
        AwardList list = Awards.AcademicExcellenceList(policy, [AwardCandidate.From("Abad", average, [raised, high], false), AwardCandidate.From("Cruz", average, [high, high], false)]);
        list.Awardees.Should().Equal("Abad", "Cruz");
        list.CouldDiffer.Should().Equal("Abad");
    }

    [Fact]
    public void A_grade_from_another_school_is_used_as_it_was_given_and_marked()
    {
        const string Outside = """, "outsideGrades": [ { "school": "Invented School", "term": 1, "grade": 55, "evidence": "Card of term 1" } ] """;

        JsonNode output = Of("finalGrade", """ "termGrades": [null, 80, 80] """ + Outside);
        output["finalGrade"]!.GetValue<int>().Should().Be(72, "55 is not raised to 60");
        output["couldDiffer"]!.GetValue<bool>().Should().BeFalse("nor in any other reading");
        Reading(Of("finalGrade", """ "termGrades": [null, 50, 80] """ + Outside, more: """, "settings": { "floorPlace": "finalGrade" }"""), "reportCard.minimumGradePlace")!["grade"]!
            .GetValue<int>().Should().Be(65, "60 is only for the 50 of this school");
        TermMark.From(new OutsideGrade("Invented School", 1, 55.5m, "Card")).Grade.Should().BeNull();
        output["outsideTerms"]!.AsArray().Select(term => term!.GetValue<int>()).Should().Equal(1);
        Keys(output).Should().Contain("transferee.outsideGrade");

        Refused("finalGrade", """ "termGrades": [70, 80, 80] """ + Outside).Should().Contain("two grades");
        Refused("finalGrade", """ "termGrades": [null, 80, 80] """ + Outside.Replace("55", "55.5", StringComparison.Ordinal)).Should().Contain("whole");
        Refused("finalGrade", """ "termGrades": [null, 80, 80] """ + Outside.Replace("Card of term 1", " ", StringComparison.Ordinal)).Should().Contain("evidence");
    }

    [Fact]
    public void An_award_with_an_average_the_final_grades_do_not_give_has_a_warning()
    {
        Of("award", """ "generalAverage": 95, "finalGrades": [85, 85], "hasDerogatoryRecord": false """)["warnings"]!.AsArray().Should().ContainSingle();
        Of("award", """ "generalAverage": 90, "finalGrades": [80, 100], "hasDerogatoryRecord": false """)["warnings"]!.AsArray().Should().BeEmpty();
    }
}
