using System.Text.Json.Nodes;
using PhSchool.Rules.Grading;

namespace PhSchool.GradeRunner;

/// <summary>Operations of a whole school year.</summary>
internal static class YearOperations
{
    private enum AwardKind
    {
        AcademicExcellence,
        AcademicExcellenceList,
        LearningArea,
    }

    public static JsonObject FinalGrade(CaseContext given) => Output.Of(
        SumAndCount(given.Input, "termGrades") is (int sum, int count)
            ? FinalGrading.FromSum(given.Policy, sum, count)
            : FinalGrading.Compute(given.Policy, Marks(given, given.Input), TermsTaught(given)),
        "finalGrade",
        Final);

    public static JsonObject CompositeGrade(CaseContext given)
    {
        string area = given.Input.TextOrNull("area") ?? "MAPEH";
        IReadOnlyList<CaseInput> parts = given.Input.Objects("parts");
        IReadOnlyList<int>? terms = TermsTaught(given);
        if (parts.Any(part => part.Has("finalGrade")))
        {
            List<(string, int)> finals = [.. parts.Select(part => (part.Text("name"), given.Grade(part, "finalGrade")))];
            RefuseTheRest(parts);
            return Output.Of(CompositeGrading.FromPartFinals(given.Policy, area, finals), "finalGrade", Final);
        }

        List<CompositePart> read = [.. parts.Select(part => new CompositePart(part.Text("name"), Marks(given, part)))];
        RefuseTheRest(parts);
        JsonObject output = Output.Of(CompositeGrading.Compute(given.Policy, area, read, terms), "finalGrade", Composite);
        if (output["finalGrade"] is null)
        {
            output["state"] = "held";
        }

        return output;
    }

    public static JsonObject GeneralAverage(CaseContext given)
    {
        if (SumAndCount(given.Input, "learningAreas") is (int sum, int count))
        {
            return Output.Of(GeneralAverages.FromSum(given.Policy, sum, count), "generalAverage", Average);
        }

        IReadOnlyList<CaseInput> areas = given.Input.Objects("learningAreas");
        List<GradedArea> read = [.. areas.Select(area => new GradedArea(
            area.Text("name"), given.GradeOrNull(area, "finalGrade"), area.NumberOrNull("units")))];
        RefuseTheRest(areas);
        return Output.Of(GeneralAverages.Compute(given.Policy, read), "generalAverage", Average);
    }

    public static JsonObject Remedial(CaseContext given) => Output.Of(
        Remedials.Compute(given.Policy, given.Grade(given.Input, "finalGrade"), given.Grade(given.Input, "remedialClassMark")),
        "recomputedFinalGrade",
        Remedial);

    public static JsonObject Promotion(CaseContext given)
    {
        CaseInput input = given.Input;
        _ = input.NumberOrNull("generalAverage");
        if (given.Policy.Numerical is null)
        {
            return RecordedDecision(given);
        }

        if (input.WholeOrNull("failed") is int failed)
        {
            return Output.Of(Promotions.FromCounts(given.Policy, failed, input.WholeOrNull("stillFailed")), "outcome", Promotion);
        }

        IReadOnlyList<CaseInput> areas = input.Objects("learningAreas");
        List<YearEndArea> read = [.. areas.Select(area => new YearEndArea(
            area.Text("name"),
            given.GradeOrNull(area, "finalGrade"),
            given.GradeOrNull(area, "remedialClassMark"),
            area.Has("prerequisiteOf") ? area.Texts("prerequisiteOf") : null))];
        RefuseTheRest(areas);
        return Output.Of(Promotions.Decide(given.Policy, read), "outcome", Promotion);
    }

    public static JsonObject Award(CaseContext given)
    {
        AwardKind kind = given.Input.ChoiceOrNull<AwardKind>("award") ?? AwardKind.AcademicExcellence;
        if (kind == AwardKind.AcademicExcellence)
        {
            return Output.Of(Awards.AcademicExcellence(given.Policy, Candidate(given, given.Input, "")), "qualifies", result => new JsonObject
            {
                ["qualifies"] = result.Qualifies,
                ["schoolChooses"] = result.SchoolChooses,
                ["reasons"] = Output.Texts(result.Reasons),
                ["dependsOnRounding"] = result.DependsOnRounding,
            });
        }

        IReadOnlyList<CaseInput> learners = given.Input.Objects("learners");
        IReadOnlyList<string> awardees;
        if (kind == AwardKind.LearningArea)
        {
            Answer<IReadOnlyList<string>> batch = Awards.InLearningArea(
                given.Policy, [.. learners.Select(learner => new AreaGrade(learner.Text("name"), given.Grade(learner, "finalGrade")))]);
            awardees = batch.IsGiven ? batch.Value : throw new InputException(string.Join(" ", batch.Reasons));
        }
        else
        {
            awardees = Awards.AcademicExcellenceList(
                given.Policy, [.. learners.Select(learner => Candidate(given, learner, learner.Text("name")))]);
        }

        RefuseTheRest(learners);
        return new JsonObject { ["state"] = "given", ["awardees"] = Output.Texts(awardees) };
    }

    public static JsonObject Absence(CaseContext given)
    {
        AbsenceDecision? decision = null;
        if (given.Input.ObjectOrNull("decision") is CaseInput read)
        {
            decision = new AbsenceDecision(
                read.FlagOrNull("exempted") ?? throw read.Missing("exempted"),
                read.TextOrNull("reason") ?? "",
                read.TextOrNull("document"),
                read.DateOrNull("decidedOn") ?? throw read.Missing("decidedOn"));
            read.RefuseTheRest();
        }

        return Output.Of(
            Absences.Check(given.Policy, given.Input.Whole("classDays"), given.Input.Number("daysAbsent"), decision),
            "overLimit",
            result => new JsonObject
            {
                ["overLimit"] = result.OverLimit,
                ["percent"] = Output.Shown(result.Percent),
                ["percentExact"] = result.Percent.ToString(),
                ["limitPercent"] = given.Policy.Absences.LimitPercent.Value,
                ["mostDaysAllowed"] = result.MostDaysAllowed,
                ["schoolHeadMustDecide"] = result.SchoolHeadMustDecide,
                ["contactParents"] = result.ContactParents,
                ["automaticFailingGrade"] = given.Policy.Absences.FailsAutomatically.Value,
                ["assumptions"] = Output.Assumptions(result.Assumptions),
            });
    }

    /// <summary>One mark for each item, in term order. A null is a term without a grade yet.</summary>
    private static List<TermMark> Marks(CaseContext given, CaseInput from)
    {
        List<TermMark> marks = [];
        foreach (decimal? grade in from.Numbers("termGrades"))
        {
            int term = marks.Count + 1;
            marks.Add(grade is decimal value
                ? TermMark.From(term, given.Rounded($"term {term}", value), given.Rules)
                : new TermMark(term, null));
        }

        return marks;
    }

    private static IReadOnlyList<int>? TermsTaught(CaseContext given) => given.Input.Has("termsTaught")
        ? [.. given.Input.Numbers("termsTaught").Select(term =>
            term is >= 1 and <= 3 && decimal.Truncate(term.Value) == term ? (int)term : throw new InputException("termsTaught is a list of 1, 2 or 3."))]
        : null;

    private static AwardCandidate Candidate(CaseContext given, CaseInput from, string name)
    {
        bool? record = from.FlagOrNull("hasDerogatoryRecord");
        if (given.Policy.Numerical is null)
        {
            _ = from.Has("generalAverage");
            _ = from.Has("finalGrades");
            return new AwardCandidate(name, 0, [], record);
        }

        IReadOnlyList<int> grades = [.. from.Numbers("finalGrades").Select(grade =>
            given.Rounded("finalGrades", grade ?? throw new InputException("finalGrades has a grade that is missing.")))];
        return new AwardCandidate(name, from.Number("generalAverage"), grades, record);
    }

    /// <summary>A sum with a count, given in place of the list, or null when the list is given.</summary>
    private static (int Sum, int Count)? SumAndCount(CaseInput input, string list)
    {
        if (!input.Has("sum") && !input.Has("count"))
        {
            return null;
        }

        return input.Has(list)
            ? throw new InputException($"Give '{list}', or 'sum' with 'count', not both.")
            : (input.Whole("sum"), input.Whole("count"));
    }

    private static JsonObject Average(GeneralAverageResult result) => new()
    {
        ["generalAverage"] = result.Average,
        ["beforeRounding"] = Output.BeforeRounding(result.Mean),
        ["mean"] = Output.Shown(result.Mean),
        ["meanExact"] = result.Mean.ToString(),
        ["totalUnits"] = result.TotalUnits,
        ["descriptor"] = result.Descriptor.English,
        ["couldDiffer"] = result.OtherReadings.Count > 0,
        ["otherReadings"] = Output.Readings(result.OtherReadings),
        ["assumptions"] = Output.Assumptions(result.Assumptions),
    };

    private static JsonObject Final(FinalGradeResult result) => new()
    {
        ["finalGrade"] = result.Grade,
        ["beforeRounding"] = Output.BeforeRounding(result.Mean),
        ["mean"] = Output.Shown(result.Mean),
        ["meanExact"] = result.Mean.ToString(),
        ["passed"] = result.Passed,
        ["descriptor"] = result.Descriptor.English,
        ["termsAveraged"] = result.TermsAveraged.Count == 0
            ? null
            : new JsonArray([.. result.TermsAveraged.Select(term => (JsonNode)term)]),
        ["couldDiffer"] = result.OtherReadings.Count > 0,
        ["otherReadings"] = Output.Readings(result.OtherReadings),
        ["assumptions"] = Output.Assumptions(result.Assumptions),
    };

    private static JsonObject Composite(CompositeResult result)
    {
        JsonObject output = result.Final.IsGiven ? Final(result.Final.Value) : Output.Held("finalGrade", result.Final.Reasons);
        output.Remove("state");
        output["termGrades"] = new JsonArray([.. result.Terms.Select(term => (JsonNode?)term.Grade)]);
        output["finalGradeInOtherOrder"] = result.OtherOrder;
        output["ordersDiffer"] = result.Final.IsGiven ? result.OtherOrder != result.Final.Value.Grade : null;
        output["parts"] = Output.List(result.Parts, part => new JsonObject
        {
            ["name"] = part.Name,
            ["finalGrade"] = part.Final.IsGiven ? part.Final.Value.Grade : null,
        });
        output["failedParts"] = Output.Texts(result.FailedParts);
        output["warnings"] = Output.Texts(result.Warnings);
        return output;
    }

    private static JsonObject Remedial(RemedialResult result) => new()
    {
        ["recomputedFinalGrade"] = result.RecomputedFinalGrade,
        ["mean"] = Output.Shown(result.Mean),
        ["meanExact"] = result.Mean.ToString(),
        ["passed"] = result.Passed,
        ["passDependsOnRounding"] = result.PassDependsOnRounding,
        ["assumptions"] = Output.Assumptions(result.Assumptions),
    };

    private static JsonObject Promotion(PromotionResult result) => new()
    {
        ["outcome"] = Output.Word(result.Outcome),
        ["isFinal"] = result.IsFinal,
        ["reason"] = result.Reason,
        ["failedAreas"] = Output.Texts(result.FailedAreas),
        ["remedials"] = Output.List(result.Remedials, area => new JsonObject
        {
            ["name"] = area.Name,
            ["recomputedFinalGrade"] = area.Remedial.RecomputedFinalGrade,
            ["passed"] = area.Remedial.Passed,
        }),
        ["backSubjects"] = Output.Texts(result.BackSubjects),
        ["termsForBackSubjects"] = result.TermsForBackSubjects,
        ["blockedSubjects"] = Output.Texts(result.BlockedSubjects),
        ["dependsOnRounding"] = result.DependsOnRounding,
        ["assumptions"] = Output.Assumptions(result.Assumptions),
    };

    private static JsonObject RecordedDecision(CaseContext given)
    {
        if (given.Input.ObjectOrNull("decision") is not CaseInput read)
        {
            return new JsonObject
            {
                ["state"] = "given",
                ["outcome"] = "schoolDecides",
                ["isFinal"] = false,
                ["reason"] = "Promotion is a decision the school records here. Nothing is worked out from ratings, and retention is never automatic.",
            };
        }

        KeyStageOneDecision decision = new(
            read.FlagOrNull("retain") ?? throw read.Missing("retain"),
            read.TextOrNull("reason"),
            read.TextOrNull("interventions"),
            read.DateOrNull("parentsConsultedOn"));
        read.RefuseTheRest();
        IReadOnlyList<string> problems = KeyStageOne.Problems(given.Policy, decision);
        return new JsonObject
        {
            ["state"] = problems.Count == 0 ? "given" : "held",
            ["outcome"] = problems.Count > 0 ? null : decision.Retain ? "retained" : "promoted",
            ["isFinal"] = problems.Count == 0,
            ["reasons"] = Output.Texts(problems),
        };
    }

    private static void RefuseTheRest(IReadOnlyList<CaseInput> items)
    {
        foreach (CaseInput item in items)
        {
            item.RefuseTheRest();
        }
    }
}
