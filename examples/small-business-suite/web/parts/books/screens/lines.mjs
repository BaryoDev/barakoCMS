// The lines of a journal entry as they are typed, with what is still missing to make both sides equal.
import { html, Stack, Row, Button, SearchPicker, MoneyInput, TextInput, Select, Checkbox, Notice, KeyFigure, KeyFigures, money, checkMoney, dec, useState } from '../../../shell/kit.mjs';
import { typed } from './common.mjs';

const isNamed = (line) => Boolean(line.account || line.debit || line.credit || line.memo || line.project || line.fund);
export const newLine = (id) => ({ id, account: '', debit: '', credit: '', memo: '', project: '', fund: '' });
export const filled = (lines) => lines.filter(isNamed);

export function sidesOf(lines) {
  const add = (side) => lines.reduce((sum, line) => sum.add(typed(line[side])), dec(0));
  const [debit, credit] = [add('debit'), add('credit')];
  return { debit, credit, off: debit.sub(credit) };
}

function amountProblem({ debit, credit }) {
  const [noDebit, noCredit] = [typed(debit).isZero(), typed(credit).isZero()];
  if (noDebit && noCredit) return 'Write its debit or its credit.';
  return noDebit || noCredit ? '' : 'Write a debit or a credit, not both.';
}

/** What has to be put right before the entry can be saved, in words, or ''. */
export function checkLines(lines, { mayDiffer = false } = {}) {
  const used = filled(lines);
  for (const [index, line] of used.entries()) {
    const wrong = checkMoney(line.debit) || checkMoney(line.credit) || (!line.account && 'Choose the account.') || amountProblem(line);
    if (wrong) return `Line ${index + 1}: ${wrong}`;
  }
  if (used.length < (mayDiffer ? 1 : 2)) return mayDiffer ? 'Write at least one line.' : 'Write at least two lines.';
  const { off } = sidesOf(used);
  return off.isZero() || mayDiffer ? '' : `Debits and credits differ by ${money(off.abs())}. They must be equal.`;
}

function Difference({ lines, ready, words }) {
  const { debit, credit, off } = sidesOf(lines);
  const side = off.cmp(0) > 0 ? 'credit' : 'debit';
  const state = !off.isZero() ? { tone: 'wait', note: words ?? `Put ${money(off.abs())} more on the ${side} side` } : debit.isZero() ? { note: 'Nothing written yet' } : { tone: 'good', note: ready };
  return html`<div aria-live="polite"><${KeyFigures} label="Both sides">
    <${KeyFigure} label="Debits" type="money" value=${debit} /><${KeyFigure} label="Credits" type="money" value=${credit} />
    <${KeyFigure} label="Difference" type="money" value=${off.abs()} ...${state} />
  <//></div>`;
}

/** The last line with an account and no amount yet can take the whole difference. */
function takesDifference(lines) {
  const { off } = sidesOf(lines);
  const at = lines.findLastIndex((line) => line.account && !line.debit && !line.credit);
  return off.isZero() || at < 0 ? null : { at, side: off.cmp(0) > 0 ? 'credit' : 'debit', amount: off.abs().toFixed(2) };
}

const cell = (grow, basis) => ({ flex: `${grow} 1 ${basis}`, minWidth: 0 });

function Line({ line, index, options, more, projects, funds, change, remove }) {
  const set = (name) => (value) => change(line.id, { [name]: value });
  const at = `line ${index + 1}`;
  return html`<fieldset style=${{ display: 'flex', flexWrap: 'wrap', gap: '8px', alignItems: 'end', padding: '12px 0', borderTop: '1px solid var(--line)' }}>
    <legend class="unseen">Line ${index + 1}</legend>
    <div style=${cell(4, '240px')}><${SearchPicker} label=${`Account, ${at}`} value=${line.account} onValue=${set('account')} options=${options} placeholder="Number or name" /></div>
    <div style=${cell(1, '120px')}><${MoneyInput} label="Debit" currency="" min="0" value=${line.debit} onValue=${(value) => change(line.id, { debit: value, ...(value && { credit: '' }) })} /></div>
    <div style=${cell(1, '120px')}><${MoneyInput} label="Credit" currency="" min="0" value=${line.credit} onValue=${(value) => change(line.id, { credit: value, ...(value && { debit: '' }) })} /></div>
    <${Button} quiet icon="trash" aria-label=${`Remove ${at}`} onClick=${() => remove(line.id)} />
    ${more && html`<div style=${cell(4, '240px')}><${TextInput} label="Note" value=${line.memo} onValue=${set('memo')} /></div>
      ${projects.length > 0 && html`<div style=${cell(2, '180px')}><${Select} label="Project" value=${line.project} onValue=${set('project')} options=${[{ value: '', label: 'None' }, ...projects]} /></div>`}
      ${funds.length > 0 && html`<div style=${cell(2, '180px')}><${Select} label="Fund" value=${line.fund} onValue=${set('fund')} options=${[{ value: '', label: 'None' }, ...funds]} /></div>`}`}
  </fieldset>`;
}

/** form.values.lines is the list. words replaces what is said while the two sides differ. */
export function LinesEditor({ form, ctx, options, projects = [], funds = [], words, ready = 'Equal. Ready to save.' }) {
  const { lines } = form.values;
  const [more, setMore] = useState(() => lines.some((line) => line.memo || line.project || line.fund));
  const put = (make) => form.set((values) => ({ lines: make(values.lines) }));
  const change = (id, patch) => put((list) => {
    const next = list.map((line) => (line.id === id ? { ...line, ...patch } : line));
    return isNamed(next.at(-1)) ? [...next, newLine(ctx.id())] : next;
  });
  const remove = (id) => put((list) => { const next = list.filter((line) => line.id !== id); return next.length > 0 ? next : [newLine(ctx.id())]; });
  const rest = takesDifference(lines);
  return html`<${Stack}>
    <div>${lines.map((line, index) => html`<${Line} key=${line.id} ...${{ line, index, options, more, projects, funds, change, remove }} />`)}</div>
    <${Row}>
      <${Button} icon="plus" onClick=${() => put((list) => [...list, newLine(ctx.id())])}>Add a line<//>
      ${rest && html`<${Button} onClick=${() => change(lines[rest.at].id, { [rest.side]: rest.amount })}>Put ${money(rest.amount)} as ${rest.side} on line ${rest.at + 1}<//>`}
      <${Checkbox} label=${projects.length + funds.length > 0 ? 'Note, project or fund for each line' : 'Note for each line'} value=${more} onValue=${setMore} />
    <//>
    <${Difference} lines=${lines} ready=${ready} words=${words?.(sidesOf(lines))} />
    ${form.errors.lines && html`<${Notice} tone="bad">${form.errors.lines}<//>`}
  <//>`;
}
