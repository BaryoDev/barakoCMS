namespace PhSchool.Module;

public static class SchoolCapabilities
{
    /// <summary>Create this module's content types in the school signed in to.</summary>
    public const string SetUp = "set_up_school";

    /// <summary>Read one learner's record across school years.</summary>
    public const string ReadLearnerRecord = "read_learner_record";

    /// <summary>Read who is in a class. A teacher still sees only the classes they teach.</summary>
    public const string ReadClassList = "read_class_list";

    /// <summary>Move an enrolment on: assess, enrol, transfer out, drop, complete or cancel.</summary>
    public const string TakeEnrolmentStep = "take_enrolment_step";

    /// <summary>Take back a completion made by mistake, with a reason on record.</summary>
    public const string UndoCompletion = "undo_enrolment_completion";

    /// <summary>Post a payment and void an entry.</summary>
    public const string PostToLedger = "post_to_school_ledger";

    /// <summary>Read a learner's statement of account.</summary>
    public const string ReadStatement = "read_statement_of_account";

    /// <summary>Charge the fees of a whole grade level and set its due dates.</summary>
    public const string AssessGradeLevel = "assess_grade_level";

    /// <summary>Run the check for mistakes in voucher records.</summary>
    public const string CheckVouchers = "check_voucher_records";

    /// <summary>Fill the school's own copy of an official form.</summary>
    public const string FillOfficialForms = "fill_official_forms";

    /// <summary>Save the scores of a class. A teacher still writes only in the classes they teach.</summary>
    public const string RecordGrades = "record_grades";

    /// <summary>Read grades. A teacher sees the classes they teach and an adviser the section they advise.</summary>
    public const string ReadGrades = "read_grades";

    /// <summary>Read the grades of every class.</summary>
    public const string ReadAllGrades = "read_all_grades";

    /// <summary>Lock a term. A teacher still locks only the classes they teach.</summary>
    public const string LockTerm = "lock_term";

    /// <summary>Lock a term of any class.</summary>
    public const string LockAnyTerm = "lock_any_term";

    /// <summary>Open a locked term again, with a reason on record.</summary>
    public const string ReopenTerm = "reopen_term";

    /// <summary>Take back an attendance mark. Only the adviser of the section does.</summary>
    public const string TakeAttendance = "take_attendance";

    /// <summary>Read who works at the school, by name and role.</summary>
    public const string ReadStaffList = "read_staff_list";

    /// <summary>Find a learner by name. Who may not find any learner finds those they teach or advise.</summary>
    public const string SearchLearners = "search_learners";

    /// <summary>Find every learner of the school.</summary>
    public const string FindAnyLearner = "find_any_learner";

    /// <summary>Read who is in any section. An adviser reads the section they advise without it.</summary>
    public const string ReadAnySectionList = "read_any_section_list";

    /// <summary>Read weights, heights and remarks on a child's health, which is sensitive personal data.</summary>
    public const string ReadHealthRecords = "read_health_records";

    /// <summary>Read the record of government assistance and of a tuition increase, which one section of the law asks for.</summary>
    public const string ReadAssistance = "read_assistance_record";

    /// <summary>Give out a report card, which keeps it as it was given.</summary>
    public const string IssueReportCards = "issue_report_cards";

    /// <summary>Read the report cards that were given out.</summary>
    public const string ReadIssuedReportCards = "read_issued_report_cards";

    /// <summary>Read who gets an award, which also tells of a derogatory record.</summary>
    public const string ReadAwards = "read_awards";

    public static IReadOnlyList<string> All { get; } =
    [
        SetUp, ReadLearnerRecord, ReadClassList, TakeEnrolmentStep, PostToLedger, ReadStatement, AssessGradeLevel, CheckVouchers,
        FillOfficialForms, RecordGrades, ReadGrades, ReadAllGrades, LockTerm, LockAnyTerm, ReopenTerm, TakeAttendance,
        ReadStaffList, SearchLearners, FindAnyLearner, ReadAnySectionList, ReadHealthRecords, ReadAssistance, UndoCompletion,
        IssueReportCards, ReadIssuedReportCards, ReadAwards,
    ];
}
