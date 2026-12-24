import { html, Screen, Form, useForm, DateInput, TextInput, Loading, Notice, Button, dec, money } from '../../../shell/kit.mjs';
import { CODES } from '../chart.mjs';
import { openingBalances, postEntry } from '../commands.mjs';
import { typed, useChart, useProjectNames } from './common.mjs';
import { LinesEditor, checkLines, filled, newLine } from './lines.mjs';

const debits = (lines) => money(lines.reduce((sum, line) => sum.add(typed(line.debit)), dec(0)), { currency: true });

function useEntryForm({ ctx, run, navigate, command, draft, mayDiffer, initial, title }) {
  return useForm({
    draft, initial: { date: ctx.businessDate, description: '', lines: [newLine('1'), newLine('2')], ...initial },
    check: ({ date, description, lines }) => ({ date: !date && 'Choose the date.', description: !description.trim() && 'Write what this entry is for.', lines: checkLines(lines, { mayDiffer }) }),
    submit: ({ date, description, lines }) => run(command, { date, description: description.trim(), lines: filled(lines).map(({ id, ...line }) => line) }, {
      saved: ({ result }) => ({ title: title(description.trim(), lines), detail: 'Open it to see its number, print it or reverse it.', openLabel: 'Open the entry', open: () => navigate('books-journal', { id: result.id }) }),
    }),
  });
}

const NoChart = ({ navigate }) => html`<${Notice} tone="wait" title="There are no accounts yet" action=${html`<${Button} onClick=${() => navigate('books-accounts')}>Go to the accounts<//>`}>Set up the list of accounts first.<//>`;

/** An entry written by the bookkeeper. It cannot be saved until both sides are equal. */
export function EntryScreen({ store, ctx, run, navigate }) {
  const chart = useChart(store);
  const projects = useProjectNames(store);
  const form = useEntryForm({ ctx, run, navigate, command: postEntry, draft: 'books-entry', title: (what, lines) => `Entry saved: ${what}, ${debits(lines)}` });
  return html`<${Screen} title="Write a journal entry" sub="For what no other part posts: depreciation, a loan, a correction. What you type is kept on this device until you save.">
    <${Loading} of=${chart}>${() => (chart.accounts.length === 0 ? html`<${NoChart} navigate=${navigate} />` : html`<${Form} form=${form} submitLabel="Save the entry" hotkey="F9" onCancel=${() => navigate('books-journal')} cancelLabel="Back to the journal">
      <${DateInput} label="Date" required ...${form.field('date')} />
      <${TextInput} label="What it is for" required placeholder="Depreciation for December" ...${form.field('description')} />
      <${LinesEditor} ...${{ form, ctx }} options=${chart.options} funds=${chart.funds} projects=${[...projects].map(([value, label]) => ({ value, label }))} />
    <//>`)}<//>
  <//>`;
}

/** What the business had and owed on the day it started with these books. The owner's capital takes the difference. */
export function OpeningScreen({ store, ctx, run, navigate }) {
  const chart = useChart(store);
  const form = useEntryForm({ ctx, run, navigate, command: openingBalances, draft: 'books-opening', mayDiffer: true, initial: { description: 'Opening balances' }, title: () => 'Opening balances saved' });
  const words = ({ off }) => (off.isZero() ? '' : `Goes to ${chart.nameOf(CODES.ownerEquity)} as a ${off.cmp(0) > 0 ? 'credit' : 'debit'}`);
  return html`<${Screen} title="Opening balances" sub="Write what the business has as debits and what it owes as credits, on the day before the first entry. This is done once.">
    <${Loading} of=${chart}>${() => (chart.accounts.length === 0 ? html`<${NoChart} navigate=${navigate} />` : html`<${Form} form=${form} submitLabel="Save the opening balances" onCancel=${() => navigate('books-accounts')} cancelLabel="Back to the accounts">
      <${DateInput} label="Date" required ...${form.field('date')} />
      <${TextInput} label="Description" required ...${form.field('description')} />
      <${LinesEditor} ...${{ form, ctx, words }} options=${chart.options} funds=${chart.funds} />
    <//>`)}<//>
  <//>`;
}
