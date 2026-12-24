using barakoCMS.Models;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Roles;
using static PhSchool.Module.ContentTypes.FieldShapes;
using static PhSchool.Module.ContentTypes.SchoolTypeDefinitions;

namespace PhSchool.Module.ContentTypes;

/// <summary>What grades are made of, and what people decide about them. No type here holds a computed grade.</summary>
internal static class GradeTypeDefinitions
{
    public static IReadOnlyList<ContentTypeDefinition> All() =>
    [
        GradingPolicy(), ApprovedWeights(), ClassRecordItem(), Score(), ScoreExcuse(), LearningRating(), YearEndRating(),
        OutsideGrade(), TermLock(), TermReopening(), MovedTermDecision(),
        HeadDecision(), RemedialMark(), AwardClearance(), ReportCardIssue(),
    ];

    private static ContentTypeDefinition GradingPolicy() => Type(
        SchoolTypes.GradingPolicy, "Grading policy",
        "How the school adopted DepEd Order 015, s. 2026 for one school year, and its answers to what the order leaves open.",
        [OneEach("OnePolicyPerYear", "SchoolYear")],
        Reference("SchoolYear", SchoolTypes.SchoolYear).Required(), Choice("Adoption", Choices.Adoptions.Keys).Required(),
        Text("ApprovalNumber", 100), Date("ApprovedOn"), Whole("PassMark", 1, 100),
        Choice("IntermediateRounding", Choices.IntermediateRoundings.Keys), Choice("HalfRounding", Choices.HalfRoundings.Keys),
        Choice("LowestGradePlace", Choices.FloorPlaces.Keys), Choice("PartsOrder", Choices.CompositeOrders.Keys), YesNo("RemedialGradeIsRounded"));

    private static ContentTypeDefinition ApprovedWeights() => Type(
        SchoolTypes.ApprovedWeights, "Approved weights", "Weights the Regional Office approved instead of those in the order.",
        [OneEach("OneRowPerGroup", "Policy", "WeightGroup")],
        Reference("Policy", SchoolTypes.GradingPolicy).Required(), Choice("WeightGroup", Choices.WeightGroups.Keys).Required(),
        Whole("WrittenWorks", 0, 100).Required(), Whole("PerformanceTasks", 0, 100).Required(), Whole("Examinations", 0, 100).Required());

    // Component stays text, because a school set up before the kinds were fixed has it as text. The hook holds it to them.
    private static ContentTypeDefinition ClassRecordItem() => Type(
        SchoolTypes.ClassRecordItem, "Class record item",
        $"One assessment given to a class in a term. Component is one of {string.Join(", ", AssessmentComponents.All)}.",
        Reference("Class", SchoolTypes.Class).Required(), Reference("Term", SchoolTypes.Term).Required(),
        Text("Component", 40).Required(), Text("Title").Required(),
        Number("HighestPossibleScore", 0.01m).Required(), Date("GivenOn").Required());

    private static ContentTypeDefinition Score() => Type(
        SchoolTypes.Score, "Score", "What one learner got on one class record item.",
        [OneEach("OneScorePerItem", "Item", "Enrolment")],
        Reference("Item", SchoolTypes.ClassRecordItem).Required(), Reference("Class", SchoolTypes.Class).Required(),
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Number("Points", 0m).Required()).Clearable();

    private static ContentTypeDefinition ScoreExcuse() => Type(
        SchoolTypes.ScoreExcuse, "Excused score", "One learner excused from one class record item. Whoever records it is the one who approved it.",
        [OneEach("OneExcusePerItem", "Item", "Enrolment")],
        Reference("Item", SchoolTypes.ClassRecordItem).Required(), Reference("Class", SchoolTypes.Class).Required(),
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Text("Reason", 500).Required(), UserId("ApprovedBy"), YesNo(Cancelling.Flag), Text(Cancelling.Reason, 500));

    private static ContentTypeDefinition LearningRating() => Type(
        SchoolTypes.LearningRating, "Learning rating", "The descriptive rating of one learner in one learning area for one term.",
        [OneEach("OneRatingPerTerm", "Class", "Term", "Enrolment")],
        Reference("Class", SchoolTypes.Class).Required(), Reference("Term", SchoolTypes.Term).Required(),
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Text("Code", 10).Required(), Text("Narrative", 1000)).Clearable();

    private static ContentTypeDefinition YearEndRating() => Type(
        SchoolTypes.YearEndRating, "Year-end rating", "The descriptive rating of one learner in one learning area for the whole year.",
        [OneEach("OneRatingPerYear", "Class", "Enrolment")],
        Reference("Class", SchoolTypes.Class).Required(), Reference("Enrolment", SchoolTypes.Enrolment).Required(), Text("Code", 10).Required()).Clearable();

    private static ContentTypeDefinition OutsideGrade() => Type(
        SchoolTypes.OutsideGrade, "Grade from another school", "A term grade a transferee brought, or the rating at a grade level that has ratings. It is kept as the other school gave it.",
        [OneEach("OneGradePerTerm", "Class", "Term", "Enrolment")],
        Reference("Class", SchoolTypes.Class).Required(), Reference("Term", SchoolTypes.Term).Required(),
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Text("School").Required(), Whole("Grade", 0, 100), Text("Code", 10),
        Text("Evidence", 500).Required(), YesNo(Cancelling.Flag), Text(Cancelling.Reason, 500));

    private static ContentTypeDefinition MovedTermDecision() => Type(
        SchoolTypes.MovedTermDecision, "Term of a learner who moved",
        "Which scores or ratings count for a learner who went to another section before the term was locked. Class is the one the learner is in now.",
        [OneEach("OneDecisionPerTerm", "Class", "Term", "Enrolment")],
        Reference("Class", SchoolTypes.Class).Required(), Reference("Term", SchoolTypes.Term).Required(), Reference("Enrolment", SchoolTypes.Enrolment).Required(),
        Choice("Choice", Choices.MovedTermChoices.Keys).Required(), Reference("FromClass", SchoolTypes.Class),
        Text("Reason", 500).Required(), UserId("By"), Text("At", 40));

    private static ContentTypeDefinition TermLock() => Type(
        SchoolTypes.TermLock, "Locked term", "From here on nothing changes the grades of this class in this term.",
        [OneEach("OneLockPerStep", "Class", "Term", "Step")],
        Reference("Class", SchoolTypes.Class).Required(), Reference("Term", SchoolTypes.Term).Required(),
        Whole("Step", 1, 10000), UserId("By"), Text("At", 40));

    private static ContentTypeDefinition TermReopening() => Type(
        SchoolTypes.TermReopening, "Reopened term", "A locked term opened again, with the reason.",
        [OneEach("OneReopeningPerStep", "Class", "Term", "Step")],
        Reference("Class", SchoolTypes.Class).Required(), Reference("Term", SchoolTypes.Term).Required(),
        Text("Reason", 500).Required(), Whole("Step", 1, 10000), UserId("By"), Text("At", 40));

    private static ContentTypeDefinition HeadDecision() => Type(
        SchoolTypes.HeadDecision, "Decision of the school head",
        "What the school head decided where the rules leave it to people. About absences it says Exempted, about retention Retain, and about promotion Outcome.",
        [OneEach("OneDecisionOnEach", "Enrolment", "About")],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Choice("About", Choices.DecisionSubjects.Keys).Required(),
        YesNo("Exempted"), YesNo("Retain"), Choice("Outcome", Choices.Outcomes.Keys), Date("DecidedOn").Required(), Date("ParentsConsultedOn"),
        Text("Reason", 1000).Required().OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
        Text("Document", 500).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal),
        Text("Interventions", 1000).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal), YesNo(Cancelling.Flag),
        Text(Cancelling.Reason, 500).OnlyFor(SchoolRoles.Registrar, SchoolRoles.Principal));

    private static ContentTypeDefinition RemedialMark() => Type(
        SchoolTypes.RemedialMark, "Summer Remedial Class mark",
        "What a learner got in the Summer Remedial Class for one learning area. Subject is the whole area, such as MAPEH, and not a part of it.",
        [OneEach("OneMarkPerArea", "Enrolment", "Subject")],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Reference("Subject", SchoolTypes.Subject).Required(),
        Whole("Mark", 0, 100).Required(), Date("CompletedOn").Required(), YesNo(Cancelling.Flag), Text(Cancelling.Reason, 500));

    private static ContentTypeDefinition AwardClearance() => Type(
        SchoolTypes.AwardClearance, "Award clearance", "Whether a learner has a derogatory record this school year. Without this entry no award is decided for them.",
        [OneEach("OneAnswerPerEnrolment", "Enrolment")],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), YesNo("HasDerogatoryRecord").Required());

    // No role reads it through the entry routes, because Card holds a whole report card. Its own endpoints do.
    private static ContentTypeDefinition ReportCardIssue() => Type(
        SchoolTypes.ReportCardIssue, "Issued report card", "One report card as it was given out. It never changes.",
        [OneEach("OneIssuePerVersion", "Enrolment", "ThroughTerm", "Version")],
        Reference("Enrolment", SchoolTypes.Enrolment).Required(), Whole("ThroughTerm", 1, 12).Required(), Text("Comment", 500).OnlyFor(SchoolRoles.Registrar),
        Whole("Version", 1, 10000), UserId("By"), Text("At", 40), Text("Card", 200000).OnlyFor());
}
