using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Whether the money the programmes paid is the money that was billed, no more and no less, and in the right order.</summary>
internal sealed class ReceiptChecks
{
    private readonly VoucherIndex _index;
    private readonly FindingLog _log;
    private readonly GrantChecks _grants;
    private readonly Receipts _receipts;
    private readonly ReceiptLog _found;
    private readonly CancelledPaidLines _cancelled;
    private readonly Dictionary<string, BillingReceivable> _bills;
    private readonly List<VoucherBillingLine> _partPaid = [];

    public ReceiptChecks(VoucherIndex index, FindingLog log, GrantChecks grants, Receipts receipts, CancelledPaidLines cancelled)
    {
        _cancelled = cancelled;
        _index = index;
        _log = log;
        _grants = grants;
        _receipts = receipts;
        _found = new ReceiptLog(index, log);
        _bills = (index.Records.Receivables ?? []).GroupBy(b => b.BillingId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    /// <summary>One learner under one programme: what is billed, and what came in for it.</summary>
    private sealed class Claim(LearnerCase learner, string programme, Receipts receipts)
    {
        public LearnerCase Learner { get; } = learner;

        public string Programme { get; } = programme;

        public IReadOnlyList<VoucherBillingLine> Lines { get; } = learner.LinesOf(programme);

        public IReadOnlyList<SubsidyPayment> Account { get; } = receipts.OnAccount(learner.LearnerId, programme);

        public List<VoucherBillingLine> Paid => [.. Lines.Where(l => l.Status == BillingLineStatus.Paid)];

        public List<VoucherBillingLine> Sent => [.. Lines.Where(l => l.Status == BillingLineStatus.Sent)];

        /// <summary>Lines the programme has paid a part of, so they are rightly still sent.</summary>
        public List<VoucherBillingLine> PartPaid => [.. Sent.Where(l => l.ReceivedAmount > Centavos.Zero && l.ReceivedAmount < l.Amount)];

        public List<VoucherBillingLine> WithMoney => [.. Paid, .. PartPaid];

        public Centavos OnAccount => receipts.HasOnlyReturns(Learner.LearnerId, Programme) ? receipts.Kept(Learner.LearnerId, Programme) : Total(Account.Select(p => p.Amount));

        /// <summary>What came in beyond the lines marked paid and the parts written on the others.</summary>
        public Centavos Beyond => Account.Count > 0
            ? OnAccount - Total(Paid.Select(l => l.Amount)) - Total(PartPaid.Select(l => l.ReceivedAmount!.Value))
            : Total(Lines.Except(WithMoney).Select(l => l.ReceivedAmount ?? Centavos.Zero));

        public string Describe(IReadOnlyList<VoucherBillingLine> lines, bool isOnAccounts)
        {
            string onLines = lines.All(l => l.ReceivedAmount is null) ? "No amount received is written there" : $"It says PHP {Total(lines.Select(l => l.ReceivedAmount ?? Centavos.Zero))} was received";
            string onAccount = Account.Count > 0 ? $", and the account shows PHP {OnAccount} from the programme" : isOnAccounts ? ", and the account shows no payment from the programme" : string.Empty;
            return $"{Text.LinesFirst(lines)} {Text.Verb(lines.Count, "bills", "bill")} PHP {Total(lines.Select(l => l.Amount))}. {onLines}{onAccount}.";
        }
    }

    public void AgainstTheLines()
    {
        foreach ((LearnerCase learner, string programme) in _grants.Claims().Where(c =>
            c.Learner is { BilledTwice: false, AmountReported: false, TwoProgrammesReported: false } && !_receipts.IsReported(c.Learner.LearnerId, c.Programme)))
        {
            Claim claim = new(learner, programme, _receipts);
            bool isReported = ReportCancelled(claim) || ReportCancelledWithoutAmount(claim) || ReportDivided(claim) || ReportTooMuch(claim) || ReportNotMarked(claim) || ReportPaidLines(claim);
            if (!isReported)
            {
                CheckDates(claim);
                _partPaid.AddRange(claim.PartPaid);
            }
        }

        _cancelled.Finish();
        BillsMarkedPaid();
        ReportPartPaid();
        _found.Finish(_receipts);
    }

    private bool ReportCancelled(Claim claim)
    {
        string id = claim.Learner.LearnerId;
        List<VoucherBillingLine> cancelled = [.. claim.Account.Count > 0 ? _receipts.OnCancelledLines(id, claim.Programme) : _receipts.CancelledAndNotReplaced(id, claim.Programme)];
        Centavos kept = claim.Account.Count > 0 ? claim.Beyond : Total(cancelled.Select(l => l.ReceivedAmount!.Value));
        if (cancelled.Count == 0 || kept <= Centavos.Zero)
        {
            return false;
        }

        _receipts.Report([(id, claim.Programme)]);
        List<VoucherBillingLine> samePart = [.. claim.Lines.Where(l => cancelled.Any(c => RepeatedBills.BillTheSamePart(c, l)))];
        List<VoucherBillingLine> again = [.. samePart.Except(claim.WithMoney)];
        List<VoucherBillingLine> paid = [.. samePart.Intersect(claim.WithMoney)];
        List<RecordRef> records = [.. Ref.Lines(cancelled), .. Ref.Case(claim.Learner), .. Ref.Payments(claim.Account)];
        string stillHere = $"{Text.LinesFirst(cancelled)} {Text.Verb(cancelled.Count, "was", "were")} cancelled, and PHP {kept} paid for {Text.Verb(cancelled.Count, "it", "them")} is still here.";
        void Say(FindingSeverity severity, string problem, string evidence, string action) => _log.Add(VoucherCodes.PaidLineCancelled, severity, records, problem, evidence, action);
        CancelledPaidLines.Rest rest = again.Count > 0 ? CancelledPaidLines.Rest.AskedAgain : claim.WithMoney.Count > 0 ? CancelledPaidLines.Rest.Paid : CancelledPaidLines.Rest.None;
        List<VoucherBillingLine> others = again.Count > 0 ? again : paid.Count > 0 ? paid : claim.WithMoney;
        Action alone = again.Count > 0
            ? () => Say(
                FindingSeverity.Error,
                $"The programme already paid for learner {id}, and the same part of the year is billed again.",
                $"{stillHere} {Text.LinesFirst(again)} {Text.Verb(again.Count, "bills", "bill")} it again.",
                $"Look at why {Text.Lines(cancelled)} {Text.Verb(cancelled.Count, "was", "were")} cancelled. If the new line only replaces the old one, mark it paid with the same amount and day. If not, take it off the billing. The programme must not be asked twice.")
            : paid.Count > 0
            ? () => Say(
                FindingSeverity.Warning,
                $"The programme paid twice for one part of the year of learner {id}, and one of the two lines is cancelled.",
                $"{stillHere} {Text.LinesFirst(paid)} {Text.Verb(paid.Count, "is", "are")} paid for the same part of the year.",
                $"Keep {Text.Lines(paid)} as {Text.Verb(paid.Count, "it is", "they are")}. Look at the bank record. If the money came twice, it goes back: PHP {kept}. Ask the programme office how, and post the return with its day. If the payment was only entered twice, void the extra entry.")
            : () => Say(
                FindingSeverity.Warning,
                $"The programme paid for a line of learner {id} that is now cancelled.",
                stillHere,
                $"Look at the bank record and at why the line was cancelled. If the learner had a right to the money, bill the line again and mark it paid. If not, the money goes back: PHP {kept}. Post the return with its day.");
        _cancelled.Add(new CancelledPaidLines.Entry(id, cancelled, rest, others, kept, records, alone));
        return true;
    }

    /// <summary>
    /// Money on the account that no live line accounts for, while a cancelled line asked for exactly that. The line that
    /// is left bills another part of the year, and marking it paid would claim money that never came for it.
    /// </summary>
    private bool ReportCancelledWithoutAmount(Claim claim)
    {
        List<VoucherBillingLine> cancelled = [.. _receipts.OnCancelledLinesWithoutAmount(claim.Learner.LearnerId, claim.Programme)];
        List<VoucherBillingLine> asked = cancelled.FirstOrDefault(l => l.Amount == claim.Beyond) is { } one ? [one] : cancelled;
        if (claim.Beyond <= Centavos.Zero || asked.Count == 0 || Total(asked.Select(l => l.Amount)) != claim.Beyond)
        {
            return false;
        }

        _receipts.Report([(claim.Learner.LearnerId, claim.Programme)]);
        _index.Corrected.AlsoOnBill(asked);
        List<VoucherBillingLine> open = [.. claim.Sent.Except(claim.PartPaid)];
        List<RecordRef> records = [.. Ref.Lines(asked), .. Ref.Case(claim.Learner), .. Ref.Payments(claim.Account)];
        Centavos beyond = claim.Beyond;
        _cancelled.Add(new CancelledPaidLines.Entry(claim.Learner.LearnerId, asked, claim.WithMoney.Count > 0 ? CancelledPaidLines.Rest.Paid : CancelledPaidLines.Rest.None, claim.WithMoney, beyond, records, () => _log.Add(
            VoucherCodes.PaidLineCancelled,
            FindingSeverity.Warning,
            records,
            $"Money came in for learner {claim.Learner.LearnerId}, and the line that asked for that amount is cancelled.",
            $"PHP {claim.Beyond} was received that no line accounts for. {Text.LinesFirst(asked)} asked for it and {Text.Verb(asked.Count, "was", "were")} cancelled, with no amount received written there."
            + (open.Count == 0 ? string.Empty : $" {Text.LinesFirst(open)} {Text.Verb(open.Count, "bills", "bill")} another part of the year."),
            $"Look at the bank record and at the programme's payment advice for which bill the money was. If it was for {Text.Lines(asked)}, find out why {Text.Verb(asked.Count, "it was", "they were")} cancelled. If the learner had a right to it, bill it again and mark that new line paid. If not, the money goes back: PHP {claim.Beyond}. Post the return with its day."
            + (open.Count == 0 ? string.Empty : $" Only if the payment advice names the bill of {Text.Lines(open)}, enter it there."))));
        return true;
    }

    /// <summary>One line says more than it bills and another less. No more came in than was billed, so only the entries are wrong.</summary>
    private bool ReportDivided(Claim claim)
    {
        List<VoucherBillingLine> withMoney = [.. claim.Lines.Where(l => l.ReceivedAmount > Centavos.Zero)];
        List<VoucherBillingLine> above = [.. withMoney.Where(l => l.ReceivedAmount > l.Amount)];
        List<VoucherBillingLine> below = [.. withMoney.Where(l => l.ReceivedAmount < l.Amount)];
        Centavos received = Total(withMoney.Select(l => l.ReceivedAmount!.Value));
        Centavos billed = Total(withMoney.Select(l => l.Amount));
        bool isShortToo = received < billed && withMoney.TrueForAll(l => l.Status == BillingLineStatus.Paid);
        if (above.Count == 0 || received > billed || isShortToo || (claim.Account.Count > 0 && claim.OnAccount != received))
        {
            return false;
        }

        Centavos moved = Total(above.Select(l => l.ReceivedAmount!.Value - l.Amount));
        _found.Add(new Receipt(
            VoucherCodes.PaymentDivided,
            FindingSeverity.Warning,
            claim.Learner,
            [.. above, .. below],
            claim.Account,
            Centavos.Zero,
            $"What the programme paid for learner {claim.Learner.LearnerId} is divided wrongly over the lines.",
            $"{Text.LinesFirst(above)} {Text.Verb(above.Count, "says", "say")} PHP {moved} more than billed, and {Text.Lines(below)} {Text.Verb(below.Count, "says", "say")} less. "
            + (received == billed ? $"The total is right: PHP {received}." : $"The total is PHP {received}, no more than the PHP {billed} that was billed."),
            _ => "Look at the payment advice and correct the received amount on each line. No money moves."));
        return true;
    }

    /// <summary>How much more the lines with money say was received than they bill, all of them together.</summary>
    private static Centavos AboveOnLines(IEnumerable<VoucherBillingLine> lines)
    {
        List<VoucherBillingLine> withMoney = [.. lines.Where(l => l.ReceivedAmount is not null)];
        return withMoney.Exists(l => l.ReceivedAmount > l.Amount) ? Total(withMoney.Select(l => l.ReceivedAmount!.Value - l.Amount)) : Centavos.Zero;
    }

    private bool ReportTooMuch(Claim claim)
    {
        List<VoucherBillingLine> billed = [.. claim.Paid, .. claim.Sent];
        Centavos onLines = AboveOnLines(billed);
        Centavos onAccount = billed.Count == 0 ? Centavos.Zero : claim.OnAccount - Total(billed.Select(l => l.Amount));
        Centavos extra = onLines > onAccount ? onLines : onAccount;
        if (extra <= Centavos.Zero)
        {
            return false;
        }

        _found.Add(new Receipt(
            VoucherCodes.PaidTooMuch,
            FindingSeverity.Error,
            claim.Learner,
            billed,
            claim.Account,
            extra,
            $"More was received from the programme than was billed for learner {claim.Learner.LearnerId}.",
            $"{claim.Describe(billed, isOnAccounts: false)} That is PHP {extra} too much.",
            amount => $"Look at the bank record first. If an amount was typed wrong or a payment was entered twice, correct that entry and nothing goes back. If the programme really paid too much, the money goes back: PHP {amount}."));
        return true;
    }

    private bool ReportNotMarked(Claim claim)
    {
        if (claim.Beyond <= Centavos.Zero)
        {
            return false;
        }

        List<VoucherBillingLine> sent = [.. claim.Sent.Except(claim.PartPaid)];
        if (sent.Count == 0 && claim.PartPaid.Count > 0)
        {
            return false;
        }

        if (sent.Count > 0)
        {
            _found.Add(new Receipt(
                VoucherCodes.NotMarkedPaid,
                FindingSeverity.Warning,
                claim.Learner,
                sent,
                claim.Account,
                claim.Beyond,
                $"Money came in for learner {claim.Learner.LearnerId}, and the billing line is not marked paid.",
                $"{Text.LinesFirst(sent)} {Text.Verb(sent.Count, "bills", "bill")} PHP {Total(sent.Select(l => l.Amount))}, and PHP {claim.Beyond} was received that no paid line accounts for.",
                _ => "Look at the bank record. If it is the whole amount, mark the line paid with the amount and the day it was received. If it is a first part, write the amount and the day on the line and leave it as sent. If the money was for something else, correct the entry."));
            return true;
        }

        if (claim.Paid.Count > 0)
        {
            return false;
        }

        _found.Add(new Receipt(
            VoucherCodes.PaidBeforeBilled,
            FindingSeverity.Warning,
            claim.Learner,
            claim.Lines,
            claim.Account,
            claim.Beyond,
            $"Money from the programme is recorded for learner {claim.Learner.LearnerId}, whose bill was never sent.",
            $"PHP {claim.Beyond} was received, and {Text.Lines(claim.Lines)} {Text.Verb(claim.Lines.Count, "is still a draft", "are still drafts")}.",
            _ => "Mark the bill as sent if it went out. If it did not, find out what the money was for."));
        return true;
    }

    private bool ReportPaidLines(Claim claim)
    {
        List<VoucherBillingLine> paid = claim.Paid;
        List<VoucherBillingLine> withMoney = claim.WithMoney;
        if (withMoney.Count == 0)
        {
            return false;
        }

        bool isOnAccounts = _receipts.AreOnAccounts(claim.Programme);
        List<VoucherBillingLine> without = [.. paid.Where(l => l.ReceivedAmount is null)];
        Centavos billed = Total(paid.Select(l => l.Amount));
        Centavos received = Total(paid.Select(l => l.ReceivedAmount ?? Centavos.Zero));
        string id = claim.Learner.LearnerId;
        if (without.Count > 0)
        {
            _found.Add(new Receipt(
                VoucherCodes.PaymentIncomplete, FindingSeverity.Warning, claim.Learner, without, claim.Account, Total(without.Select(l => l.Amount)),
                $"The billing line of learner {id} is marked paid with no amount received.",
                claim.Describe(without, isOnAccounts),
                _ => "Enter the amount and the day from the bank record, then check again."));
            return true;
        }

        Centavos onLines = Total(withMoney.Select(l => l.ReceivedAmount!.Value));
        if (isOnAccounts && claim.OnAccount != onLines)
        {
            ReportDiffers(claim, withMoney, onLines);
            return true;
        }

        if (received < billed)
        {
            _found.Add(new Receipt(
                VoucherCodes.PaidShort, FindingSeverity.Warning, claim.Learner, paid, claim.Account, billed - received,
                $"The programme paid less than was billed for learner {id}.",
                $"{claim.Describe(paid, isOnAccounts)} PHP {billed - received} is missing.",
                amount => $"Look at the bank record first, and correct the amount if it was typed wrong. If it is right, ask the programme office why, and ask for the PHP {amount} if it is still owed. The family is not billed for it until that is known."));
            return true;
        }

        return false;
    }

    private void ReportDiffers(Claim claim, List<VoucherBillingLine> withMoney, Centavos onLines)
    {
        Centavos apart = claim.OnAccount > onLines ? claim.OnAccount - onLines : onLines - claim.OnAccount;
        string id = claim.Learner.LearnerId;
        List<VoucherBillingLine> unmatched = WithoutAPayment(withMoney, claim.Account);
        List<VoucherBillingLine> notPosted = NotPosted(withMoney, unmatched, onLines - claim.OnAccount);
        bool isOnSome = unmatched.Count > 0 && claim.OnAccount >= onLines - Total(unmatched.Select(l => l.ReceivedAmount!.Value));
        List<VoucherBillingLine> wrong = notPosted.Count > 0 ? notPosted : isOnSome ? unmatched : withMoney;
        Centavos others = onLines - Total(wrong.Select(l => l.ReceivedAmount!.Value));
        string evidence = wrong.Count == withMoney.Count
            ? $"{claim.Describe(withMoney, true)} They are PHP {apart} apart."
            : $"{Text.LinesFirst(wrong)} {Text.Verb(wrong.Count, "says", "say")} PHP {Total(wrong.Select(l => l.ReceivedAmount!.Value))} was received. Beside the PHP {others} for the rest, the account shows {(notPosted.Count > 0 ? "nothing" : $"PHP {claim.OnAccount - others}")} from the programme. They are PHP {apart} apart.";
        _found.Add(new Receipt(
            VoucherCodes.PaymentDiffers, FindingSeverity.Warning, claim.Learner, wrong, claim.Account, apart,
            $"The bill and the account of learner {id} do not show the same payment from the programme.",
            evidence,
            _ => "Look at the bank record and correct the one that is wrong. The money may also stand on the account as a payment of the family, and then that entry is corrected. If it was sent back, the line should not say paid.")
        {
            IsNotPosted = notPosted.Count > 0,
        });
    }

    /// <summary>Lines for which the account has no entry of the same amount, the same day first.</summary>
    private static List<VoucherBillingLine> WithoutAPayment(List<VoucherBillingLine> lines, IReadOnlyList<SubsidyPayment> account)
    {
        List<SubsidyPayment> open = [.. account.Where(p => p.Amount > Centavos.Zero)];
        foreach (SubsidyPayment back in account.Where(p => p.Amount.IsNegative))
        {
            int undone = open.FindIndex(p => p.Id == back.TakesBackId);
            undone = undone >= 0 ? undone : open.FindIndex(p => p.Amount == -back.Amount);
            if (undone >= 0)
            {
                open.RemoveAt(undone);
            }
        }

        List<VoucherBillingLine> left = [.. lines.OrderBy(l => l.ReceivedOn)];
        foreach (bool isSameDay in new[] { true, false })
        {
            foreach (VoucherBillingLine line in left.ToList())
            {
                int at = open.FindIndex(p => p.Amount == line.ReceivedAmount && (!isSameDay || p.ReceivedOn == line.ReceivedOn));
                if (at >= 0)
                {
                    open.RemoveAt(at);
                    left.Remove(line);
                }
            }
        }

        return left;
    }

    /// <summary>The lines that are missing on the account when they come to exactly what is missing there, the latest first.</summary>
    private static List<VoucherBillingLine> NotPosted(List<VoucherBillingLine> lines, List<VoucherBillingLine> unmatched, Centavos missing)
    {
        List<VoucherBillingLine> latest = [.. lines.OrderBy(l => unmatched.Contains(l) ? 0 : 1).ThenByDescending(l => l.ReceivedOn).ThenByDescending(l => l.Id, StringComparer.Ordinal)];
        return Enumerable.Range(1, latest.Count).Select(n => latest.Take(n).ToList()).FirstOrDefault(some => Total(some.Select(l => l.ReceivedAmount!.Value)) == missing) ?? [];
    }

    private void CheckDates(Claim claim)
    {
        List<VoucherBillingLine> undated = [.. claim.WithMoney.Where(l => l.ReceivedOn is null)];
        if (undated.Count > 0)
        {
            _found.Add(new Receipt(
                VoucherCodes.PaymentIncomplete, FindingSeverity.Warning, claim.Learner, undated, claim.Account, Total(undated.Select(l => l.Amount)),
                $"The billing line of learner {claim.Learner.LearnerId} says money was received, and not on what day.",
                $"{Text.LinesFirst(undated)} {Text.Verb(undated.Count, "says", "say")} PHP {Total(undated.Select(l => l.ReceivedAmount!.Value))} was received and not when.",
                _ => "Enter the day from the bank record, then check again."));
            return;
        }

        HashSet<string> takenBack = [.. claim.Account.Select(p => p.TakesBackId).OfType<string>()];
        List<(DateOnly On, DateOnly? Billed)> days =
        [
            .. claim.WithMoney.Where(l => !IsTheBillsOwnDay(l.BillingId, l.ReceivedOn!.Value)).Select(l => (l.ReceivedOn!.Value, BilledOn(l))),
            .. claim.Account
                .Where(p => !p.Amount.IsNegative && p.TakesBackId is null && !takenBack.Contains(p.Id) && !claim.WithMoney.Any(l => IsTheBillsOwnDay(l.BillingId, p.ReceivedOn)))
                .Select(p => (p.ReceivedOn, claim.WithMoney.Select(BilledOn).Min())),
        ];
        if (_index.Records.AsOf is { } today && days.Any(d => d.On > today))
        {
            _found.Add(new Receipt(
                VoucherCodes.DateNotPossible, FindingSeverity.Warning, claim.Learner, claim.WithMoney, claim.Account, Centavos.Zero,
                $"A payment for learner {claim.Learner.LearnerId} is dated after the day of this check.",
                $"It says {Text.Day(days.Max(d => d.On))}, and today is {Text.Day(today)}.",
                _ => "Correct the day from the bank record."));
        }
        else if (days.Any(d => d.On < d.Billed))
        {
            (DateOnly on, DateOnly? billed) = days.Where(d => d.On < d.Billed).Min();
            _found.Add(new Receipt(
                VoucherCodes.PaidBeforeBilled, FindingSeverity.Warning, claim.Learner, claim.WithMoney, claim.Account, Centavos.Zero,
                $"The payment for learner {claim.Learner.LearnerId} is dated before the bill.",
                $"It says {Text.Day(on)}, and the bill was made on {Text.Day(billed!.Value)}. The claim is on {Text.Lines(claim.WithMoney)}.",
                _ => "Correct the day of the payment or of the bill. If both are right, find out what the money was for."));
        }
    }

    private DateOnly? BilledOn(VoucherBillingLine line) => _bills.GetValueOrDefault(line.BillingId)?.BilledOn;

    /// <summary>A day that is wrong on the bill itself is one mistake, however many lines repeat it.</summary>
    private bool IsTheBillsOwnDay(string billingId, DateOnly day) =>
        _bills.TryGetValue(billingId, out BillingReceivable? bill) && bill.PaidOn == day && (bill.PaidOn < bill.BilledOn || bill.PaidOn > _index.Records.AsOf);

    private void BillsMarkedPaid()
    {
        ILookup<string, VoucherBillingLine> lines = _index.OpenCases.SelectMany(c => c.Lines).ToLookup(l => l.BillingId, StringComparer.Ordinal);
        foreach (BillingReceivable bill in _bills.Values.OrderBy(b => b.BillingId, StringComparer.Ordinal))
        {
            CheckBillDays(bill, wasSent: lines[bill.BillingId].Any(l => l.Status != BillingLineStatus.Draft));
            ReportWithoutLines(bill);
            List<VoucherBillingLine> open = [.. lines[bill.BillingId].Where(l => l.Status != BillingLineStatus.Paid && !_receipts.IsReported(l.LearnerId, l.ProgrammeId))];
            if (bill.PaidOn is not { } paidOn || open.Count == 0)
            {
                continue;
            }

            _found.CoverNotMarked(open);
            _log.Add(
                VoucherCodes.NotMarkedPaid,
                FindingSeverity.Warning,
                [Ref.Billing(bill.BillingId), .. Ref.Lines(open), .. open.Select(l => Ref.Learner(l.LearnerId))],
                $"Bill {bill.BillingId} is marked paid, and {open.Count} of its {Text.Count(lines[bill.BillingId].Count(), "line")} {Text.Verb(open.Count)} not.",
                $"It was paid on {Text.Day(paidOn)}. {Text.LinesFirst(open)} {Text.Verb(open.Count, "comes", "come")} to PHP {Total(open.Select(l => l.Amount))}.",
                "Look at the bank record. Mark each line paid with the amount and the day it was received. If the programme left a learner out, ask why and keep the answer. If the bill was not paid, take the day off it.");
        }
    }

    private void ReportWithoutLines(BillingReceivable bill)
    {
        List<VoucherBillingLine> own = [.. _index.Records.BillingLines.Where(l => l.BillingId == bill.BillingId)];
        if (bill.PaidOn is not { } paidOn || own.Exists(l => l.Status != BillingLineStatus.Cancelled || l.ReceivedAmount > Centavos.Zero) || IsAccountedFor(own))
        {
            return;
        }

        _log.Add(
            VoucherCodes.PaidBillWithoutLines,
            FindingSeverity.Warning,
            [Ref.Billing(bill.BillingId), .. Ref.Lines(own)],
            $"Bill {bill.BillingId} was paid and has no learner on it.",
            $"It was paid on {Text.Day(paidOn)}. {(own.Count == 0 ? "No line is entered" : $"{Text.LinesFirst(own)} {Text.Verb(own.Count, "was", "were")} cancelled")}, so nobody can see for whom the money came.",
            "Look at the bill that was sent and at the payment advice, and enter a line for each learner. If the bill was entered by mistake, take the day of payment off it.");
    }

    /// <summary>Another finding speaks of the money for these cancelled lines, or it went back.</summary>
    private bool IsAccountedFor(List<VoucherBillingLine> cancelled)
    {
        List<(string Learner, string Programme)> people = [.. cancelled.Select(l => (l.LearnerId, l.ProgrammeId)).Distinct()];
        bool IsSpokenOf((string Learner, string Programme) p) => _receipts.IsReported(p.Learner, p.Programme) || _found.IsAbout(p.Learner, p.Programme);
        return people.Exists(p => IsSpokenOf(p) || _receipts.InAndOut(p.Learner, p.Programme).WentBack > Centavos.Zero)
            && people.TrueForAll(p => IsSpokenOf(p) || _receipts.Kept(p.Learner, p.Programme) <= Centavos.Zero);
    }

    /// <summary>A programme may pay a bill in parts. The rest is still to come, and that is no mistake.</summary>
    private void ReportPartPaid()
    {
        foreach (IGrouping<string, VoucherBillingLine> bill in _partPaid.Where(l => _bills.GetValueOrDefault(l.BillingId)?.PaidOn is null).GroupBy(l => l.BillingId, StringComparer.Ordinal))
        {
            Centavos billed = Total(bill.Select(l => l.Amount));
            Centavos received = Total(bill.Select(l => l.ReceivedAmount!.Value));
            int learners = bill.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
            _log.Add(
                VoucherCodes.PartPaid,
                FindingSeverity.Info,
                [Ref.Billing(bill.Key), .. Ref.Lines(bill), .. bill.Select(l => Ref.Learner(l.LearnerId))],
                $"A part of bill {bill.Key} was paid for {Text.Count(learners, "learner")}.",
                $"PHP {received} of PHP {billed} came in, and PHP {billed - received} is still to come.",
                "When the rest comes, add it to each line and mark the line paid.");
        }
    }

    /// <summary>A bill cannot be older than the calendar year in which its school year starts.</summary>
    internal static bool IsBeforeTheYear(DateOnly day, Model.SchoolYear year) => day.Year < year.StartYear;

    private void CheckBillDays(BillingReceivable bill, bool wasSent)
    {
        DateOnly? today = _index.Records.AsOf;
        if (bill.BilledOn is { } old && IsBeforeTheYear(old, _index.Year))
        {
            _log.Add(
                VoucherCodes.DateNotPossible,
                FindingSeverity.Warning,
                [Ref.Billing(bill.BillingId)],
                $"Bill {bill.BillingId} has a date before the school year it is for.",
                $"It was made on {Text.Day(old)}, it says, and it is for {_index.Year}.",
                "Check the date on the bill that was sent, and correct it.");
            return;
        }

        bool isPaidAhead = bill.PaidOn > today;
        if (isPaidAhead || (wasSent && bill.BilledOn > today))
        {
            _log.Add(
                VoucherCodes.DateNotPossible,
                FindingSeverity.Warning,
                [Ref.Billing(bill.BillingId)],
                $"Bill {bill.BillingId} has a date after the day of this check.",
                $"It was {(isPaidAhead ? $"paid on {Text.Day(bill.PaidOn!.Value)}" : $"made on {Text.Day(bill.BilledOn!.Value)}")}, it says, and today is {Text.Day(today!.Value)}.",
                "Correct the date.");
        }
        else if (bill.PaidOn >= bill.BilledOn && bill.PaidOn < bill.DocumentsCompleteOn)
        {
            _log.Add(
                VoucherCodes.DateNotPossible,
                FindingSeverity.Warning,
                [Ref.Billing(bill.BillingId)],
                $"Bill {bill.BillingId} was paid before its papers were complete.",
                $"It was paid on {Text.Day(bill.PaidOn!.Value)}, and it says its papers were complete on {Text.Day(bill.DocumentsCompleteOn!.Value)}.",
                "Check the dates with the bank record and the receiving copy of the papers, and correct the wrong one.");
        }
        else if (bill.PaidOn < bill.BilledOn)
        {
            _log.Add(
                VoucherCodes.PaidBeforeBilled,
                FindingSeverity.Warning,
                [Ref.Billing(bill.BillingId)],
                $"Bill {bill.BillingId} was paid before it was made.",
                $"It was made on {Text.Day(bill.BilledOn!.Value)} and paid on {Text.Day(bill.PaidOn!.Value)}.",
                "Correct the date that is wrong.");
        }
    }

    /// <summary>Lines marked paid while no account of the programme shows a payment. Some schools keep it only on the bill.</summary>
    public void NotOnTheAccounts()
    {
        if (_index.Records.SubsidyPayments is null)
        {
            return;
        }

        foreach (IGrouping<string, VoucherBillingLine> programme in _index.LiveLines
            .Where(l => l.Status == BillingLineStatus.Paid && !_receipts.AreOnAccounts(l.ProgrammeId))
            .GroupBy(l => l.ProgrammeId, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            _log.Add(
                VoucherCodes.PaymentNotPosted,
                FindingSeverity.Info,
                [Ref.Programme(programme.Key), .. Ref.Lines(programme)],
                $"No account shows a payment from {programme.Key}, and {Text.Count(programme.Count(), "line")} {Text.Verb(programme.Count())} marked paid.",
                "What the programme paid was compared with the bill, and not with the learners' accounts.",
                "Post the payments to the accounts if the school keeps them there.");
        }
    }

    private static Centavos Total(IEnumerable<Centavos> amounts) => amounts.Aggregate(Centavos.Zero, (sum, amount) => sum + amount);
}
