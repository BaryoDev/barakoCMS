using System.Globalization;
using System.Text.Json;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.GradeRunner;

internal sealed record GivenGrade(int Grade, Doubts Doubts);

/// <summary>The parts every case has: the school year, the grade level and what the school decided.</summary>
internal sealed class CaseContext
{
    private readonly GradeLevel? _gradeLevel;
    private readonly PolicyAdoption? _adoption;
    private readonly SchoolChoices? _choices;
    private readonly ApprovedChanges? _changes;
    private readonly List<string> _notes = [];
    private GradingPolicy? _policy;

    public CaseContext(CaseInput given)
    {
        SchoolYear = ReadYear(given);
        _gradeLevel = ReadGradeLevel(given);
        Input = given.ObjectOrNull("input") ?? new CaseInput(JsonElement.Parse("{}"), "case.input");
        _adoption = ReadAdoption(given.ObjectOrNull("adoption"));
        _choices = ReadChoices(given.ObjectOrNull("settings"));
        _changes = ReadChanges(given.ObjectOrNull("approvedChanges"));
        given.RefuseTheRest();
    }

    public SchoolYear SchoolYear { get; }

    public CaseInput Input { get; }

    public IReadOnlyList<string> Notes => _notes;

    public GradingPolicy Policy => _policy ??= ReadPolicy();

    public NumericalGrading Rules => Policy.Numerical ?? throw new InputException(TermGrading.NotNumerical(Policy));

    /// <summary>A grade that is whole by definition. One with decimals is rounded first, and a note says so.</summary>
    public int Grade(CaseInput from, string name) => GradeOrNull(from, name) ?? throw from.Missing(name);

    public int? GradeOrNull(CaseInput from, string name) => from.NumberOrNull(name) is decimal value ? Rounded(name, value) : null;

    /// <summary>A grade with what is open about it: an exact half, and the lowest grade of a report card.</summary>
    public GivenGrade? FinalOrNull(CaseInput from, string name)
    {
        decimal? typed = from.NumberOrNull(name);
        int? withoutFloor = from.WholeOrNull(name + "WithoutFloor");
        if (typed is not decimal value)
        {
            return null;
        }

        int grade = Rounded(name, value);
        return withoutFloor < 0 || withoutFloor > grade
            ? throw new InputException($"{name}WithoutFloor is 0 up to {name}, because the lowest grade only raises a grade.")
            : new GivenGrade(grade, Doubts.OfTyped(Rules, value, withoutFloor));
    }

    public int Rounded(string name, decimal value)
    {
        if (value is < 0 or > 100)
        {
            throw new InputException($"{name} must be 0 to 100.");
        }

        int whole = ExactNumber.From(value).RoundToWhole(Rules.HalfRounding.Value);
        if (whole != value)
        {
            _notes.Add(string.Create(CultureInfo.InvariantCulture, $"{name} {value} was rounded to {whole} first, because this grade is a whole number."));
            if (Doubts.OfTyped(Rules, value).OtherReadings.FirstOrDefault(other => other.Key == Rules.HalfRounding.Key) is OtherReading other)
            {
                _notes.Add($"It is an exact half, and which way a half goes is an open question. The other way gives {other.Grade}.");
            }
        }

        return whole;
    }

    public LearningAreaGroup Group()
    {
        LearningAreaGroup? group = Input.ChoiceOrNull<LearningAreaGroup>("group");
        string? name = Input.TextOrNull("learningArea");
        if (group is null && name is null)
        {
            throw new InputException("case.input needs 'learningArea' or 'group'.");
        }

        if (group is not null)
        {
            return group.Value;
        }

        _ = Rules;
        return LearningAreas.GroupOf(name!, Policy.GradeLevel) ?? throw new InputException(
            $"'{name}' in {Policy.GradeLevel} does not say which weights it uses. Give 'group' instead: {string.Join(", ", Enum.GetNames<LearningAreaGroup>().Select(Output.Camel))}.");
    }

    private GradingPolicy ReadPolicy()
    {
        Answer<GradingPolicy> policy = GradingPolicyTable.For(
            SchoolYear, _gradeLevel ?? throw new InputException("case needs 'gradeLevel'."), _adoption, _choices, _changes);
        return policy.IsGiven ? policy.Value : throw new InputException(string.Join(" ", policy.Reasons));
    }

    private static SchoolYear ReadYear(CaseInput given) =>
        given.IsText("schoolYear") ? FromText(given.Text("schoolYear")) : new SchoolYear(given.Whole("schoolYear"));

    /// <summary>Accepts <c>2027-2028</c>, <c>2027-28</c> and <c>SY 2027-28</c>.</summary>
    private static SchoolYear FromText(string text)
    {
        string[] parts = text.Replace("SY", "", StringComparison.OrdinalIgnoreCase).Split('-', StringSplitOptions.TrimEntries);
        bool good = int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int start) && parts[0].Length == 4;
        if (good && parts.Length == 2)
        {
            int next = start + 1;
            good = parts[1] == next.ToString(CultureInfo.InvariantCulture) || parts[1] == (next % 100).ToString("00", CultureInfo.InvariantCulture);
        }

        return good && parts.Length <= 2 ? new SchoolYear(start) : throw new InputException($"'{text}' is not a school year. Write 2027 or 2027-2028.");
    }

    private static GradeLevel? ReadGradeLevel(CaseInput given)
    {
        if (!given.Has("gradeLevel"))
        {
            return null;
        }

        bool kindergarten = given.IsText("gradeLevel")
            && given.Text("gradeLevel").Trim().ToUpperInvariant() is ("K" or "KINDER" or "KINDERGARTEN");
        int level = kindergarten ? 0 : given.Whole("gradeLevel");
        return level is >= 0 and <= 12 ? new GradeLevel(level) : throw new InputException("gradeLevel is 0 (kindergarten) to 12.");
    }

    private static PolicyAdoption? ReadAdoption(CaseInput? adoption)
    {
        if (adoption is null)
        {
            return null;
        }

        PolicyAdoption read = new(
            adoption.ChoiceOrNull<AdoptionKind>("kind") ?? throw adoption.Missing("kind"),
            adoption.TextOrNull("approvalNumber"),
            adoption.DateOrNull("approvedOn"));
        adoption.RefuseTheRest();
        return read;
    }

    private static SchoolChoices? ReadChoices(CaseInput? settings)
    {
        if (settings is null)
        {
            return null;
        }

        SchoolChoices read = new(
            settings.ChoiceOrNull<IntermediateRounding>("intermediateRounding"),
            settings.ChoiceOrNull<HalfRounding>("halfRounding"),
            settings.ChoiceOrNull<FloorPlace>("floorPlace"),
            settings.ChoiceOrNull<CompositeOrder>("compositeOrder"),
            settings.FlagOrNull("remedialGradeIsRounded"));
        settings.RefuseTheRest();
        return read;
    }

    private static ApprovedChanges? ReadChanges(CaseInput? changes)
    {
        if (changes is null)
        {
            return null;
        }

        Dictionary<LearningAreaGroup, ComponentWeights>? weights = null;
        if (changes.Has("weights"))
        {
            weights = [];
            foreach (CaseInput row in changes.Objects("weights"))
            {
                LearningAreaGroup group = row.ChoiceOrNull<LearningAreaGroup>("group") ?? throw row.Missing("group");
                weights[group] = new(row.Whole("writtenWorks"), row.Whole("performanceTasks"), row.Whole("examinations"));
                row.RefuseTheRest();
            }
        }

        ApprovedChanges read = new(weights, changes.WholeOrNull("passMark"));
        changes.RefuseTheRest();
        return read;
    }
}
