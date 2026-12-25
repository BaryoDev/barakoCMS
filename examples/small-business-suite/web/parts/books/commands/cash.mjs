// Money out by voucher and money moved to the bank. Each is one paper and one journal entry, posted together.
import { CODES, MEANS } from '../chart.mjs';
import { ZERO, amountAboveZero, command, create, dateToUndo, dated, dec, fail, find, moneyFrom, needText, pastDate, textOf, transition, vatClaimOn } from './common.mjs';
import { checkCodes, journalStep, reversal } from './entries.mjs';
import { showDate } from '../../../shell/dates.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { approvalFor } from '../../shared/approval.mjs';

const NO_APPROVAL_NEEDED = ['Owner', 'Supervisor', 'Bookkeeper'];
const USUAL_LIMIT = 1000;

/**
 * What this person may pay out without an approval on a date: { limit, paid, left }, or null when there is no limit. All their vouchers of the date
 * count together, so splitting a payment changes nothing. The server holds the same rule.
 */
export async function voucherRoom(store, ctx, date = ctx.businessDate) {
  const staff = await staffOf(store, ctx);
  if (NO_APPROVAL_NEEDED.includes(staff?.Position)) return null;
  const [[business], own] = await Promise.all([store.list('business'), store.list('cashVoucher', { where: { ClerkDay: `${ctx.user?.id}|${date}` }, state: 'Posted' })]);
  const limit = dec(business?.data.VoucherLimit ?? USUAL_LIMIT);
  const paid = own.reduce((sum, { data }) => sum.add(dec(data.Amount)), ZERO);
  return { limit, paid, left: limit.sub(paid).max(ZERO) };
}

const sourceOf = (value, field) => {
  const code = MEANS[value] ?? textOf(value);
  return code || fail('Choose where the money comes from.', field);
};

const IN_A_DRAWER = [CODES.cash, CODES.chequesOnHand];
export const isInDrawer = (account) => IN_A_DRAWER.includes(account);

const dayOfShift = async (store, shift) => (shift ? (await store.get(shift))?.data.BusinessDate : undefined);

/** The shift the money comes out of, if any, and the date of the paper: that of the shift, because the report of its day counts the money. */
async function drawerAndDate(store, input, ctx, account) {
  const shift = isInDrawer(account) ? ctx.shift : undefined;
  const day = await dayOfShift(store, shift);
  if (day && input.date && input.date !== day && input.date !== ctx.businessDate) {
    fail(`Money out of the drawer belongs to the day of its shift, ${showDate(day)}. Write the date of the paper in the reference or the note.`, 'date');
  }
  return { shift, date: await pastDate(store, day ? { date: day } : input, ctx) };
}

/** { date, payee, purpose, paidFrom: 'Cash' or an account code, reference, lines: [{ account, amount, memo, project, fund }] or account and amount, inputVat, approvedBy, approvalReason }: a clerk names who approved a large amount, and why. */
export async function payVoucher(store, input, ctx) {
  const payee = needText(input.payee, 'Write who is paid.', 'payee');
  const purpose = needText(input.purpose, 'Write what the money is for.', 'purpose');
  const paidFrom = sourceOf(input.paidFrom ?? 'Cash', 'paidFrom');
  const { shift, date } = await drawerAndDate(store, input, ctx, paidFrom);
  const typed = input.lines ?? [{ account: input.account, amount: input.amount, project: input.project, fund: input.fund }];
  const lines = typed.map((line) => ({ Account: line.account, Amount: amountAboveZero(line.amount, 'lines'), Memo: line.memo, Project: line.project, Fund: line.fund }));
  const vat = moneyFrom(input.inputVat, 'inputVat', 'The input VAT');
  if (!vat.isZero()) lines.push({ Account: CODES.inputVat, Amount: vat, Memo: 'Input VAT' });
  const TaxSetting = lines.some((line) => line.Account === CODES.inputVat) ? await vatClaimOn(store, date, vat.isZero() ? 'lines' : 'inputVat') : undefined;
  await checkCodes(store, [paidFrom, ...lines.map((line) => line.Account)], lines.map((line) => line.Fund));
  if (lines.some((line) => line.Account === paidFrom)) fail('The money cannot go to the account it comes from.', 'lines');

  const amount = lines.reduce((sum, line) => sum.add(line.Amount), ZERO);
  const approval = await approvalOf(store, input, ctx, { date, payee, purpose, amount });
  const [id, journal] = [ctx.id(), ctx.id()];
  const kept = lines.map((line) => JSON.parse(JSON.stringify({ ...line, Amount: line.Amount.toNumber() })));
  const steps = [
    ...(approval ? [approval] : []),
    journalStep(journal, {
      date, key: `voucher:${id}`, origin: 'Cash', sourceId: id, taxSetting: TaxSetting, approval: approval?.id, description: `${payee}: ${purpose}`,
      lines: [...lines.map(({ Account, Amount, Memo, Project, Fund }) => ({ Account, Debit: Amount, Credit: 0, Memo, Project, Fund, Party: payee })), ...paidByFund(lines, paidFrom)],
    }),
    create('cashVoucher', id, { Key: id, Entry: journal, ...dated(date), Payee: payee, Purpose: purpose, PaidFrom: paidFrom, Reference: input.reference, Lines: kept, Amount: amount.toNumber(), TaxSetting, Shift: shift, Approval: approval?.id, ApprovedBy: approval?.data.ApprovedBy }),
  ];
  return command(ctx, input, steps, { id, journal, amount: amount.toNumber(), date });
}

async function approvalOf(store, input, ctx, { date, payee, purpose, amount }) {
  const room = await voucherRoom(store, ctx, date);
  if (!room || amount.cmp(room.left) <= 0) return null;
  if (date !== ctx.businessDate) fail('An amount that needs an approval is paid with the date of today.', 'date');
  const { approve } = await approvalFor(store, input, ctx, `Paying out more than PHP ${room.limit.toFixed(2)} in a day`);
  return approve({ action: 'Voucher', subject: payee, amount, reason: textOf(input.approvalReason) || purpose });
}

/** The money leaves the fund that bears the cost, so each fund stays in balance. */
function paidByFund(lines, paidFrom) {
  const byFund = new Map();
  for (const { Fund = '', Amount } of lines) byFund.set(Fund, (byFund.get(Fund) ?? ZERO).add(Amount));
  return [...byFund].map(([Fund, Credit]) => ({ Account: paidFrom, Debit: 0, Credit, Fund }));
}

/** { date, from: 'Cash', 'Cheque', 'Card', 'EWallet' or an account code, bankAccount, bank, amount, fee, reference, note } */
export async function depositToBank(store, input, ctx) {
  const from = sourceOf(input.from ?? 'Cash', 'from');
  const { shift, date } = await drawerAndDate(store, input, ctx, from);
  const bankAccount = textOf(input.bankAccount) || CODES.bank;
  if (bankAccount === CODES.inputVat) fail('Money is deposited to a bank or a cash account.', 'bankAccount');
  if (from === bankAccount) fail('Choose a different account to deposit to.', 'bankAccount');
  const amount = amountAboveZero(input.amount);
  const fee = moneyFrom(input.fee, 'fee', 'The bank charge');
  if (fee.cmp(amount) >= 0) fail('The bank charge must be less than the amount.', 'fee');
  await checkCodes(store, [from, bankAccount]);

  const [id, journal] = [ctx.id(), ctx.id()];
  const lines = [{ Account: bankAccount, Debit: amount.sub(fee), Credit: 0 }, { Account: from, Debit: 0, Credit: amount }];
  if (!fee.isZero()) lines.splice(1, 0, { Account: CODES.bankCharges, Debit: fee, Credit: 0 });
  const steps = [
    journalStep(journal, { date, key: `deposit:${id}`, origin: 'Cash', sourceId: id, description: `Deposit to ${textOf(input.bank) || 'the bank'}`, lines }),
    create('bankDeposit', id, {
      Key: id, Entry: journal, ...dated(date), FromAccount: from, BankAccount: bankAccount, Bank: input.bank, Amount: amount.toNumber(),
      Fee: fee.isZero() ? undefined : fee.toNumber(), Reference: input.reference, Shift: shift, Note: input.note,
    }),
  ];
  return command(ctx, input, steps, { id, journal, amount: amount.toNumber(), date });
}

/** { voucher, reason, date } */
export const voidVoucher = (store, input, ctx) => voidPaper(store, input, ctx, { type: 'cashVoucher', id: input.voucher, field: 'voucher', what: 'voucher' });
/** { deposit, reason, date } */
export const voidDeposit = (store, input, ctx) => voidPaper(store, input, ctx, { type: 'bankDeposit', id: input.deposit, field: 'deposit', what: 'deposit' });

/** Whether what was paid in this shift is in a report that was signed already. */
export const isFinal = async (store, shift) => Boolean(shift) && (await store.get(shift))?.state === 'Closed';

async function voidPaper(store, input, ctx, { type, id, field, what }) {
  const paper = await find(store, type, id, `Choose the ${what} to void.`, field);
  if (paper.state === 'Voided') fail(`This ${what} is already void.`, field);
  if (await isFinal(store, paper.data.Shift)) fail(`The shift of this ${what} is closed, so its report is final. Correct it with a new journal entry dated today.`, field);
  const reason = needText(input.reason, 'Write the reason.', 'reason');
  const date = await dateToUndo(store, paper.data.BusinessDate, { date: await dayOfShift(store, paper.data.Shift) ?? input.date }, ctx);
  const entries = await store.list('journal', { where: { SourceId: paper.id } });
  const [entry] = entries;
  // Another program may have left a paper without its entry, or an entry that is reversed already. The void then sets right what is left.
  const journal = entries.length === 1 ? ctx.id() : undefined;
  const steps = journal ? [await reversal(store, entry, { id: journal, date, reason })] : [];
  return command(ctx, input, [...steps, transition(paper.id, 'Void', { VoidReason: reason, Key: paper.id })], { id: paper.id, journal, date });
}
