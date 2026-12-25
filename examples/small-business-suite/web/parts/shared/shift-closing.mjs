// Counting a drawer and closing its shift, the same at the front desk and at the till: every way to pay has what should be there, what was counted and the
// difference, and a difference needs a note.
import { html, Screen, Panel, Stack, Columns, MoneyInput, TextInput, Form, Notice, OtherDevices, useForm, dec, money } from '../../shell/kit.mjs';
import { differencesInWords } from '../hotel/commands/shifts.mjs';
import { below, said, named } from '../hotel/screens/common.mjs';
import { CashCount, countGiven, countTotal } from '../hotel/screens/cash-count.mjs';
import { overShortWords } from '../hotel/screens/money-report.mjs';
import { Sums } from '../hotel/screens/sums.mjs';

const SLIPS = [['card', 'Card slips', ['Card']], ['cheque', 'Cheques', ['Cheque']], ['other', 'E-wallet and bank transfers', ['EWallet', 'BankTransfer']]];

/** The slips somebody has to add up. More given back than taken leaves no slip to count. */
export const slipsAsked = ({ expected, byMeans }) => SLIPS.filter(([key, , kinds]) => !below(expected[key]) && byMeans.some((m) => kinds.includes(m.means)));

/** What was typed next to what should be there: [{ key, label, expected, counted, diff }], the cash first. A slip nobody typed yet is left out. */
export function comparisonOf(report, v) {
  const typed = slipsAsked(report).filter(([key]) => String(v[key] ?? '').trim()).map(([key, label]) => ({ key, label, counted: dec(v[key]) }));
  return [{ key: 'cash', label: 'Cash', counted: countTotal(v.count) }, ...typed].map((one) => ({ ...one, expected: dec(report.expected[one.key]), diff: one.counted.sub(dec(report.expected[one.key])) }));
}

const comparedRows = (rows) => rows.flatMap(({ label, expected, counted, diff }) => [[`${label} that should be there`, expected], [`${label} counted`, counted], [diff.isZero() ? 'Difference' : overShortWords(diff), diff, 'total']]);

const offWords = (key, label, diff) => `${key === 'cash' ? overShortWords(diff) : `${label}: ${overShortWords(diff).toLowerCase()}`} by ${money(diff.abs(), { currency: true })}`;

/** `close` is the command of the part, `mustCount` refuses an empty count of a drawer that should hold cash, and children stand above the form. */
export function CloseShift({ store, run, close, report, draft, mustCount = false, onBack, onClosed, children }) {
  const { shift, expected } = report;
  const asked = slipsAsked(report);
  const isOff = (v) => comparisonOf(report, v).some(({ diff }) => !diff.isZero());
  const form = useForm({
    draft: `${draft}-${shift.id}`, initial: { count: {}, card: '', cheque: '', other: '', note: '' },
    check: (v) => ({
      count: mustCount && Object.keys(countGiven(v.count)).length === 0 && dec(expected.cash).cmp(0) > 0 && 'Count the cash first.',
      note: isOff(v) && !v.note.trim() && 'Write a short note about the difference, or count again.',
    }),
    submit: async (v) => {
      const slips = Object.fromEntries(SLIPS.map(([key]) => [key, v[key] || null]));
      await run(close, { shift: shift.id, counted: { cash: countTotal(v.count).toFixed(2), ...slips }, count: countGiven(v.count), note: v.note.trim() },
        { saved: (done) => said(`${named('Shift', shift.Number)} is closed`, differencesInWords(done?.result?.differences) || (asked.length > 0 ? 'Everything was exact.' : 'The cash was exact.'))(done) });
      onClosed();
    },
  });
  const v = form.values;
  const compared = comparisonOf(report, v);
  const off = compared.filter(({ key, counted, diff }) => !diff.isZero() && (key !== 'cash' || !counted.isZero()));
  const adviceOn = (key) => `${key === 'cash' ? 'Count' : 'Add them up'} once more. If it stays the same, write a note and close.`;
  return html`<${Screen} title=${shift.Number ? `Close shift ${shift.Number}` : 'Close the new shift'} sub="Count the drawer, then compare.">
    ${children}
    <${Form} form=${form} big submitLabel="Close the shift" hotkey="F9" onCancel=${onBack} cancelLabel="Not yet"><${Stack}>
      <${OtherDevices} store=${store} />
      <${Panel} title="1. Count the cash"><${CashCount} ...${form.field('count')} />${form.errors.count && html`<p class="error">${form.errors.count}</p>`}<//>
      ${asked.length > 0 && html`<${Panel} title="2. Add up the slips"><${Columns} min=${200}>${asked.map(([key, label]) => html`<${MoneyInput} key=${key} label=${label} required min="0" hint=${`The payments add up to ${money(expected[key])}.`} ...${form.field(key)} />`)}<//><//>`}
      <${Panel} title=${`${asked.length > 0 ? 3 : 2}. Compare`}>
        <${Sums} label="Compare" rows=${comparedRows(compared)} />
        ${off.map(({ key, label, diff }) => html`<${Notice} key=${key} tone="wait" title=${offWords(key, label, diff)}>${adviceOn(key)}<//>`)}
        <${TextInput} label="Note" name="note" multiline ...${form.field('note')} required=${isOff(v)} />
      <//>
    <//><//>
  <//>`;
}
