using System.Text.Json.Nodes;

namespace PhSchool.GradeRunner;

/// <summary>One operation for each rule. README.md describes every field.</summary>
internal static class Operations
{
    private static readonly Dictionary<string, Func<CaseContext, JsonObject>> ByName = new(StringComparer.Ordinal)
    {
        ["gradingMode"] = PolicyOperations.GradingMode,
        ["weights"] = PolicyOperations.Weights,
        ["descriptor"] = PolicyOperations.Descriptor,
        ["missingScore"] = PolicyOperations.MissingScore,
        ["calendarFacts"] = PolicyOperations.CalendarFacts,
        ["componentPercentage"] = TermOperations.ComponentPercentage,
        ["initialGrade"] = TermOperations.InitialGrade,
        ["transmute"] = TermOperations.Transmute,
        ["termGrade"] = TermOperations.TermGrade,
        ["finalGrade"] = YearOperations.FinalGrade,
        ["compositeGrade"] = YearOperations.CompositeGrade,
        ["generalAverage"] = YearOperations.GeneralAverage,
        ["remedial"] = YearOperations.Remedial,
        ["promotion"] = YearOperations.Promotion,
        ["award"] = YearOperations.Award,
        ["absence"] = YearOperations.Absence,
    };

    public static IReadOnlyCollection<string> Names => ByName.Keys;

    public static JsonObject Run(CaseInput given)
    {
        _ = given.Has("id");
        string name = given.Text("operation");
        if (!ByName.TryGetValue(name, out Func<CaseContext, JsonObject>? operation))
        {
            throw new InputException($"There is no operation '{name}'. There are: {string.Join(", ", ByName.Keys)}.");
        }

        CaseContext context = new(given);
        JsonObject output = operation(context);
        context.Input.RefuseTheRest();
        if (context.Notes.Count > 0)
        {
            output["notes"] = Output.Texts(context.Notes);
        }

        return output;
    }
}
