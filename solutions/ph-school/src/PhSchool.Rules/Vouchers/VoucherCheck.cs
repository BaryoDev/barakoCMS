namespace PhSchool.Rules.Vouchers;

/// <summary>Finds mistakes in a school's subsidy records before an auditor does.</summary>
public static class VoucherCheck
{
    /// <summary>
    /// Every finding, Errors first, and among those the false claims RA 12327 punishes. The same records give
    /// the same list whatever order they come in.
    /// </summary>
    /// <exception cref="ArgumentException">Two records of one kind share an id.</exception>
    public static IReadOnlyList<VoucherFinding> Run(VoucherRecords records)
    {
        VoucherIndex index = new(records);
        FindingLog log = new();
        GrantFinder finder = new(index);
        AttendanceView attendance = new(index);
        Receipts receipts = new(index);
        IdentityChecks identity = new(index, log, finder, receipts);
        StandingChecks standing = new(index, log, finder, attendance, receipts);
        GrantChecks grants = new(index, log, finder, receipts);
        ContinuingChecks continuing = new(index, log, grants);
        MoneyChecks money = new(index, log, grants, receipts);
        CancelledPaidLines cancelled = new(log);
        ReceiptChecks received = new(index, log, grants, receipts, cancelled);
        DocumentChecks documents = new(index, log, grants);
        CoverageChecks coverage = new(index, log, grants, continuing, attendance, receipts);
        ReadinessChecks readiness = new(index, log);

        // The order is the rule for one cause, one finding: each check skips what an earlier one has explained.
        identity.UnknownLearners();
        identity.SharedNumbers();
        standing.NotEnrolled();
        grants.BeforeTheProgrammeBegan();
        grants.DatedAnotherYear();
        identity.BillsThatRepeat();
        identity.SameLearnerTwice();
        identity.BilledInParts();
        standing.NeverAttended();
        standing.OnTheCutOff();
        standing.PresentAfterLeaving();
        standing.AttendingUpToTheCutOff();
        standing.AttendingOnlyAfterTheCutOff();
        standing.WithoutAttendanceRecord();
        standing.AttendanceThatCannotBe();
        standing.OverlappingEnrolments();
        grants.WithoutGrant();
        grants.EndedGrants();
        grants.TwoGrantsForOne();
        grants.TwoProgrammesForOne();
        grants.GradeLevels();
        grants.CertificateNumbers();
        identity.LearnerReferenceNumbers();
        identity.BirthDatesFilledIn();
        identity.BirthDates();
        identity.ProbableDuplicates();
        identity.LookAlikes();
        continuing.Repeaters();
        continuing.Transferees();
        documents.Missing();
        documents.WhenTheyCame();
        new UnclaimedMoney(index, log, receipts, cancelled).Report();
        money.AgainstTheGrant();
        money.OfTheProgrammeUnderTheFamily();
        received.AgainstTheLines();
        money.AgainstTheLedger();
        grants.EndedGrantsOnDrafts();
        money.AgainstTheCharges();
        coverage.GranteesNotBilled();
        coverage.InstalmentsNotBilled();
        coverage.Slots();
        coverage.Summary();
        standing.UndecidedStanding();
        new BillDayChecks(index, log, grants, receipts).Report();
        readiness.OtherSchools();
        readiness.InputsNotSupplied();
        readiness.ProgrammeRules();
        received.NotOnTheAccounts();
        readiness.WaitingForPayment();
        return log.Finish();
    }
}
