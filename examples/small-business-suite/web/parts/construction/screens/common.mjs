import { html, Button, Notice, Screen, StatusTag, useLoad, dec, qty, money } from '../../../shell/kit.mjs';
import { typed } from '../../books/screens/common.mjs';

export { plural, typed, useShown } from '../../books/screens/common.mjs';
export { ListTable, Paper, ReportPage, Signatures } from '../../books/screens/report.mjs';

export const BUILDERS = ['Supervisor', 'Site engineer', 'Bookkeeper'];
export const OFFICE = ['Supervisor', 'Bookkeeper'];

const PROJECT_STATES = { Bidding: ['wait', 'Quoting'], Ongoing: ['info', 'Ongoing'], Completed: ['good', 'Work finished'], Closed: ['neutral', 'Closed'], Lost: ['neutral', 'Not won'] };
const ESTIMATE_STATES = { Draft: ['wait', 'Being made'], Sent: ['info', 'With the client'], Accepted: ['good', 'Accepted'], Declined: ['neutral', 'Declined'], Superseded: ['neutral', 'Replaced'] };
export const projectState = (state) => PROJECT_STATES[state]?.[1] ?? state;
export const estimateState = (state) => ESTIMATE_STATES[state]?.[1] ?? state;
const tag = (states, state) => html`<${StatusTag} tone=${states[state]?.[0]}>${states[state]?.[1] ?? state}<//>`;
export const ProjectTag = ({ state }) => tag(PROJECT_STATES, state);
export const EstimateTag = ({ state }) => tag(ESTIMATE_STATES, state);

export const COST_KINDS = { Material: 'Materials', Labour: 'Labour', Equipment: 'Equipment', Subcontract: 'Subcontractor', Other: 'Other' };
export const PAID_FROM = { Payable: 'On account, pay the supplier later', Cash: 'Cash', Bank: 'Bank', EWallet: 'E-wallet', Wages: 'Wages, paid on payday', Stock: 'Stock' };
export const ENTRY_KINDS = { Contract: 'Contract', Variation: 'Variation order', Advance: 'Advance payment', Progress: 'Progress billing', Release: 'Retention released', Collection: 'Payment from the client', Return: 'Money given back to the client', Cancel: 'Cancellation' };
export const MEANS = { Cash: 'Cash', Cheque: 'Cheque', BankTransfer: 'Bank transfer', EWallet: 'E-wallet', Card: 'Card' };
export const optionsOf = (map, keys = Object.keys(map)) => keys.map((value) => ({ value, label: map[value] }));

export const php = (value) => money(value, { currency: true });

// A person writes 8 for eight percent; the records hold 0.08.
export const percentOf = (rate) => qty(dec(rate ?? 0).mul(dec(100)));
export const rateOf = (percent) => typed(percent).div(dec(100)).toString();

export const isMine = (store, type) => store.can('create', type);

/** In place of a page whose record is not there, such as an old link or a record of another business. */
export const NotHere = ({ title, what, navigate, to = 'construction-projects', list = 'All projects' }) => html`<${Screen} title=${title}><${Notice} tone="wait" title=${`This ${what} is not here`} action=${html`<${Button} icon="left" onClick=${() => navigate(to)}>${list}<//>`}>
  It may belong to another business, or the link is old. Choose it from the list.<//><//>`;

/** Every project as a choice. `states` leaves the others out. */
export function useProjects(store, states) {
  const read = useLoad(async () => (await store.list('project')).map(({ id, state, data }) => ({ id, state, title: data.Name, sub: [data.Number, data.ClientName].filter(Boolean).join(', '), code: data.Number })), [store]);
  const rows = (read.value ?? []).filter((project) => !states || states.includes(project.state));
  return { ...read, rows };
}

/** Amounts added and taken away one under another, each said in words: [{ label, note, value, strong }]. */
export function Steps({ rows, label }) {
  return html`<dl aria-label=${label} style=${{ margin: 0 }}>${rows.filter(Boolean).map((row) => html`<div key=${row.label} style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'baseline', gap: '16px', padding: '8px 0', borderTop: row.strong ? '2px solid var(--ink)' : '1px solid var(--line)', fontWeight: row.strong ? 650 : 400 }}>
    <dt style=${{ minWidth: 0 }}>${row.label}${row.note && html`<span style=${{ display: 'block', color: 'var(--muted)', fontSize: '0.875rem', fontWeight: 400 }}>${row.note}</span>`}</dt>
    <dd style=${{ whiteSpace: 'nowrap', fontWeight: row.strong ? 650 : 600 }}>${money(row.value)}</dd>
  </div>`)}</dl>`;
}

const share = (part, whole) => { const all = dec(whole ?? 0); return all.isZero() ? null : dec(part ?? 0).mul(dec(100)).div(all).round(0).toNumber(); };

/** How much of a budget is spent, as a bar and in words. The bar is red only when more is spent than planned. */
export function Bar({ part, whole, words = 'of the budget spent' }) {
  const percent = share(part, whole);
  if (percent === null) return html`<span class="hint">No budget</span>`;
  const over = percent > 100;
  return html`<span style=${{ display: 'grid', gap: '4px', minWidth: '120px' }}>
    <span aria-hidden="true" style=${{ display: 'block', height: '10px', borderRadius: '5px', background: 'var(--line)', overflow: 'hidden' }}><span style=${{ display: 'block', height: '100%', width: `${Math.max(0, Math.min(100, percent))}%`, background: over ? 'var(--bad)' : 'var(--sea)' }}></span></span>
    <span style=${{ fontSize: '0.875rem', color: over ? 'var(--bad)' : 'var(--muted)' }}>${percent}% ${words}${over ? ', over the budget' : ''}</span>
  </span>`;
}
