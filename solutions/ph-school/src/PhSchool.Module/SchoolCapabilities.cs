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

    /// <summary>Post a payment and void an entry.</summary>
    public const string PostToLedger = "post_to_school_ledger";

    /// <summary>Read a learner's statement of account.</summary>
    public const string ReadStatement = "read_statement_of_account";
}
