import { html, Screen, Panel, Stack, Columns, MoneyInput, TextInput, Form, Notice, OtherDevices, useForm, dec, money } from '../../../shell/kit.mjs';
import { closeShift } from '../commands.mjs';
import { differencesInWords } from '../commands/shifts.mjs';
import { below, said, named } from './common.mjs';
import { CashCount, countGiven, countTotal } from './cash-count.mjs';
import { overShortWords } from './money-report.mjs';
import { Sums } from './sums.mjs';

const OTHERS = [['card', 'Card slips', ['Card']], ['cheque', 'Cheques', ['Cheque']], ['other', 'E-wallet and bank transfers', ['EWallet', 'BankTransfer']]];

export function CloseShift({ store, ctx, run, report, onBack, onClosed }) {
  const { shift } = report;
  const { expected } = report;
  // More given back than taken leaves no slip to count
  const asked = OTHERS.filter(([key, , kinds]) => !below(expected[key]) && report.byMeans.some((m) => kinds.includes(m.means)));
  const slips = (v) => asked.filter(([key]) => String(v[key] ?? '').trim()).map(([key, label]) => ({ key, label, counted: dec(v[key]), diff: dec(v[key]).sub(dec(expected[key])) }));
  const isOff = (v) => !countTotal(v.count).eq(dec(report.expectedCash)) || slips(v).some((s) => !s.diff.isZero());
  const form = useForm({
    draft: `hotel-close-shift-${shift.id}`, initial: { count: {}, card: '', cheque: '', other: '', note: '' },
    check: (v) => ({ note: isOff(v) && !v.note.trim() && 'Write a short note about the difference, or count again.' }),
    submit: async (v) => {
      const cash = countTotal(v.count);
      await run(closeShift, { shift: shift.id, counted: { cash: cash.toFixed(2), card: v.card || null, cheque: v.cheque || null, other: v.other || null }, count: countGiven(v.count), note: v.note.trim() },
        { saved: (done) => said(`${named('Shift', shift.Number)} is closed`, differencesInWords(done?.result?.differences) || (asked.length > 0 ? 'Everything was exact.' : 'The cash was exact.'))(done) });
      ctx.update({ shift: null, businessDate: null });
      onClosed();
    },
  });
  const v = form.values;
  const cash = countTotal(v.count);
  const diff = cash.sub(dec(report.expectedCash));
  const words = overShortWords(diff);
  return html`<${Screen} title=${shift.Number ? `Close shift ${shift.Number}` : 'Close the new shift'} sub="Count the drawer, then compare.">
    <${Form} form=${form} big submitLabel="Close the shift" hotkey="F9" onCancel=${onBack} cancelLabel="Not yet"><${Stack}>
      <${OtherDevices} store=${store} />
      <${Panel} title="1. Count the cash"><${CashCount} ...${form.field('count')} /><//>
      ${asked.length > 0 && html`<${Panel} title="2. Add up the slips"><${Columns} min=${200}>${asked.map(([key, label]) => html`<${MoneyInput} key=${key} label=${label} required min="0" hint=${`The payments add up to ${money(expected[key])}.`} ...${form.field(key)} />`)}<//><//>`}
      <${Panel} title=${`${asked.length > 0 ? 3 : 2}. Compare`}>
        <${Sums} label="Compare" rows=${[['Cash that should be there', report.expectedCash], ['Cash counted', cash], [words === 'Exact' ? 'Difference' : words, diff, 'total'],
          ...slips(v).flatMap((s) => [[`${s.label} that should be there`, expected[s.key]], [`${s.label} counted`, s.counted], [s.diff.isZero() ? 'Difference' : overShortWords(s.diff), s.diff, 'total']])]} />
        ${!diff.isZero() && !cash.isZero() && html`<${Notice} tone="wait" title=${`${words} by ${money(diff.abs(), { currency: true })}`}>Count once more. If it stays the same, write a note and close.<//>`}
        ${slips(v).filter((s) => !s.diff.isZero()).map((s) => html`<${Notice} key=${s.key} tone="wait" title=${`${s.label}: ${overShortWords(s.diff).toLowerCase()} by ${money(s.diff.abs(), { currency: true })}`}>Add them up once more. If it stays the same, write a note and close.<//>`)}
        <${TextInput} label="Note" name="note" multiline ...${form.field('note')} required=${isOff(v)} />
      <//>
    <//><//>
  <//>`;
}
