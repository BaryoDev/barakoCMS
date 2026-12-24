namespace PhSchool.Rules.Forms.Lis;

/// <summary>
/// The guides on DepEd's LIS support site that the checks rest on. Most are of 2014 to 2016 and LIS has changed since,
/// so a check with a source is what DepEd wrote, not what somebody saw LIS do this year.
/// </summary>
internal static class LisGuides
{
    private const string Site = "https://support.lis.deped.gov.ph/support/";

    public static readonly RuleSource RequiredFields = Manual("4.3, figure 4.3-5, fields with an asterisk");
    public static readonly RuleSource SameLearner = Manual("4.3, note on page 14");
    public static readonly RuleSource ClassFirst = Manual("4, the class is chosen before the learner is enrolled");
    public static readonly RuleSource DigitInName = Questions("Exception cases, numeric characters");
    public static readonly RuleSource ShortName = Questions("Exception cases, a single character");
    public static readonly RuleSource EnrolledTwice = Guide("Data Issues Management Facility", "Multiple enrollment", "Manuals/Data%20Issues%20Management%20Facility.pdf");
    public static readonly RuleSource WithoutLrn = Guide("Request for issuance of new LRN, SY 2015-2016", "steps 1 and 2", "infographics/Request%20for%20Issuance%20of%20New%20LRN%20(SY%202015-2016).jpg");
    public static readonly RuleSource LrnLength = Guide("Basic Education Enrollment Form", "one box for each of the 12 digits of the LRN", "downloads/Enhanced-BEEF.docx");

    public static RuleSource Ours(string why) => new(why, null, null, RuleStatus.Assumption);

    private static RuleSource Manual(string part) => Guide("LIS Users Manual, chapter 4, Enrolment of Learners", part, "Manuals/Chapter%204%20-%20Enrolment%20of%20Learners.pdf");

    private static RuleSource Questions(string part) => Guide("LIS frequently asked questions", part, "downloads/FAQs.pptx");

    private static RuleSource Guide(string name, string part, string path) => new(name, part, null, RuleStatus.OfficialText, Site + path);
}
