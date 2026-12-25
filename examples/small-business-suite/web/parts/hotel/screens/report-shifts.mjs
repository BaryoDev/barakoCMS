import { html, Stack, Row, Button, Checkbox, Select, Panel, StatusTag, useState, dec, money } from '../../../shell/kit.mjs';
import { PaperTable } from './paper-table.mjs';
import { multiShiftSummary } from '../reports.mjs';
import { lateWords } from '../../shared/own-shift.mjs';
import { flat, plural, NO_NUMBER } from './common.mjs';
import { ListTable } from './list-table.mjs';
import { ReportPrint as PrintSheet, ReportScreen } from './report-kit.mjs';
import { overShortWords, slipWords } from './money-report.mjs';

const amount = (key, title) => ({ key, title, type: 'money', total: true });
// Expected and counted cash are not added up: what one shift hands to the next would be in the sum twice.
const plain = (key, title) => ({ key, title, type: 'money' });
const difference = { ...amount('overShort', 'Cash over or short'), render: (r) => (r.overShort === null ? '' : dec(r.overShort).isZero() ? 'Exact' : `${overShortWords(r.overShort)} ${money(dec(r.overShort).abs())}`) };
const slips = { key: 'slips', title: 'Card, cheques, transfers', wrap: true, value: slipWords };
const known = (x) => (x === null || x === undefined ? '' : x);
const who = [{ key: 'number', title: 'Shift', value: (r) => String(r.number || NO_NUMBER) }, { key: 'cashier', title: 'Cashier' }];
const times = [{ key: 'openedAt', title: 'Opened', type: 'datetime' }, { key: 'closedAt', title: 'Closed', type: 'datetime' }];

const summary = [...who, ...times, amount('cash', 'Cash'), amount('card', 'Card'), amount('cheque', 'Cheque'), amount('eWallet', 'E-wallet'), amount('bank', 'Bank'), amount('onCredit', 'On account'),
  amount('deposits', 'Deposits'), amount('refunds', 'Refunds'), amount('onAccount', 'Account payments'), { ...difference, value: (r) => known(r.overShort) }, slips];

/** The shifts of these days with their figures. */
async function shiftsOf(store, { from, to }) {
  const found = await store.list('shift');
  const wanted = found.map(flat).filter((s) => s.BusinessDate >= from && s.BusinessDate <= to);
  if (wanted.length === 0) return { rows: [], capped: found.capped };
  const { rows, capped } = await multiShiftSummary(store, { shifts: wanted.map((s) => s.id) });
  const lateOf = new Map(wanted.map((s) => [s.id, lateWords(s)]));
  return { rows: rows.reverse().map((row) => ({ ...row, late: lateOf.get(row.id) })), capped: capped || found.capped };
}

export function ShiftList({ store, ctx, navigate }) {
  const [ticked, setTicked] = useState([]);
  const [printing, setPrinting] = useState(false);
  const tick = (id, on) => setTicked(on ? [...ticked, id] : ticked.filter((x) => x !== id));
  const shown = (v, cashier) => v.rows.filter((r) => !cashier || r.cashier === cashier);
  return html`<${ReportScreen} ...${{ store, ctx }} title="Shifts" name="shift-list" load=${shiftsOf} intro="Open one to see its report. Tick several to add them up."
    filters=${({ chosen, set, value }) => html`<div style=${{ maxWidth: '320px' }}><${Select} label="Cashier" value=${chosen.cashier ?? ''} onValue=${(cashier) => set({ cashier })}
      options=${[{ value: '', label: 'Anybody' }, ...new Set((value?.rows ?? []).map((r) => r.cashier).filter(Boolean))]} /></div>`}
    onOpen=${(r) => navigate('hotel-shift', { id: r.id })} openLabel="Open shift" rows=${(v, chosen) => shown(v, chosen.cashier)} empty=${{ title: 'No shift on these days', body: 'Choose other days to see more.' }}
    paper=${['number', 'cashier', 'drawer', 'openedAt', 'closedAt', 'late', 'openingCash', 'expectedCash', 'countedCash', 'overShort', 'slips']} columns=${() => [
      who[0], { key: 'pick', title: 'Add up', sort: false, value: (r) => (ticked.includes(r.id) ? 'Yes' : ''), render: (r) => html`<${Checkbox} label=${html`Add<span class="unseen"> shift ${r.number || NO_NUMBER}</span>`} value=${ticked.includes(r.id)} onValue=${(on) => tick(r.id, on)} />` },
      who[1], ...times, { key: 'late', title: 'Entered late', value: (r) => r.late ?? '' }, plain('expectedCash', 'Expected'), { ...plain('countedCash', 'Counted'), value: (r) => known(r.countedCash) }, { ...difference, value: (r) => known(r.overShort) }, slips, { key: 'openingCash', title: 'Opening cash', type: 'money' }, { key: 'drawer', title: 'Drawer' },
      { key: 'state', title: 'Status', value: (r) => (r.state === 'Open' ? 'Open now' : 'Closed'), render: (r) => html`<${StatusTag} tone=${r.state === 'Open' ? 'info' : 'neutral'}>${r.state === 'Open' ? 'Open now' : 'Closed'}<//>` }]}>
    ${(v) => {
      const chosen = v.rows.filter((r) => ticked.includes(r.id));
      return chosen.length > 0 && html`<${Panel} title=${`${plural(chosen.length, 'shift')} added up`} action=${html`<${Row}><${Button} quiet onClick=${() => setTicked([])}>Untick all<//><${Button} icon="print" onClick=${() => setPrinting(true)}>Print the summary<//><//>`}>
        <${ListTable} caption="Shifts added up" search=${false} file="shift-summary" columns=${summary} rows=${chosen} /><//>
        ${printing && html`<${PrintSheet} name="shift-summary" ...${{ store, ctx }} title="Shift summary" onClose=${() => setPrinting(false)}>${() => html`<${Stack}><${PaperTable} columns=${summary} rows=${chosen} /><//>`}<//>`}`;
    }}<//>`;
}
