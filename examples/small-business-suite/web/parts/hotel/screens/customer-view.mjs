import { html, StatusTag, Dialog, Stack, Row, Button, Facts, Panel, Loading, Notice, DataTable, useLoad, useState, money, sum, showDate, dec } from '../../../shell/kit.mjs';
import { pastBookings } from '../reports.mjs';
import { usesPart } from '../../shared/owed.mjs';
import { customerIds } from '../commands/customers.mjs';
import { BOOKING_STATUS, flat, guestName, plural, numberColumn } from './common.mjs';
import { MergeDialog } from './customer-merge.mjs';
import { StatementDialog } from './customer-statement.mjs';

/** A sum that leaves something out must say so. */
export const NotAll = ({ hidden = [] }) => hidden.length > 0 && html`<${Notice} tone="wait" title="Not everything is in what they owe">You may not see what is owed for: ${hidden.join(', ')}. Ask the owner.<//>`;

const mayReadStays = (store) => ['booking', 'folioLine', 'roomNight', 'payment'].every((type) => store.definition(type) && store.can('read', type));

/** Everything of one person, also what was written under an entry that was merged into theirs. */
async function recordsOf(store, id) {
  const ids = await customerIds(store, id);
  const all = async (type) => (store.definition(type) ? (await Promise.all(ids.map((one) => store.list(type, { where: { Customer: one } })))).flat().map(flat) : []);
  const stays = mayReadStays(store) ? Promise.all(ids.map((customer) => pastBookings(store, { customer }))) : [];
  const [bookings, sales] = await Promise.all([stays, all('sale')]);
  return { stayed: bookings.reduce((all, { found }) => all + found, 0), bookings: bookings.flatMap(({ rows }) => rows).sort((a, b) => (a.Arrival < b.Arrival ? 1 : -1)), sales: sales.sort((a, b) => (a.BusinessDate < b.BusinessDate ? 1 : -1)) };
}

export function CustomerView({ store, ctx, run, navigate, row: c, owes, close, change, onChanged }) {
  const [open, setOpen] = useState(null);
  const read = useLoad(() => recordsOf(store, c.id), [store, c.id]);
  const back = () => setOpen(null);
  if (open === 'merge') return html`<${MergeDialog} ...${{ store, ctx, run, keep: c }} onClose=${back} onDone=${() => { onChanged(); close(); }} />`;
  if (open === 'statement') return html`<${StatementDialog} ...${{ store, ctx, customer: c }} onClose=${back} />`;
  const mayMerge = store.can('transition', 'customer', 'Merge');
  return html`<${Dialog} open size="large" title=${guestName(c)} onClose=${close}><${Stack}>
    <${Row}>${change && html`<${Button} main onClick=${change}>Change the details<//>`}<${Button} icon="print" onClick=${() => setOpen('statement')}>Statement of account<//>${mayMerge && html`<${Button} onClick=${() => setOpen('merge')}>Merge with another entry<//>`}<//>
    <${Facts} items=${[['Company', c.Company], ['Phone', c.Phone], ['Email', c.Email], ['Address', c.Address], ['Nationality', c.Nationality], ['Birth date', c.BirthDate && showDate(c.BirthDate)], ['ID', [c.IdKind, c.IdNumber].filter(Boolean).join(' ')],
      ['Credit limit', c.CreditLimit === undefined || c.CreditLimit === null ? '' : money(c.CreditLimit, { currency: true })], ['Days to pay', c.DaysToPay === undefined || c.DaysToPay === null ? '' : plural(c.DaysToPay, 'day')], ['Notes', c.Notes]].filter(([, value]) => value).concat([['Owes', money(owes ?? 0, { currency: true })]])} />
    <${Loading} of=${read}>${() => html`<${Records} ...${read.value} stays=${usesPart(store, ctx, 'hotel')} navigate=${navigate} />`}<//>
  <//><//>`;
}

const SALE_STATE = { Completed: 'Finished', Returned: 'All returned', Voided: 'Voided', Open: 'On hold', Cancelled: 'Dropped' };
const saleState = (sale) => (sale.Kind === 'Return' && sale.state === 'Completed' ? 'Return' : SALE_STATE[sale.state] ?? sale.state);

/** Only what stands is counted. A return is no sale, and takes its amount off. */
export function salesTitle(sales) {
  const standing = sales.filter((s) => ['Completed', 'Returned'].includes(s.state));
  const returns = standing.filter((s) => s.Kind === 'Return').length;
  const counts = [plural(standing.length - returns, 'sale'), returns > 0 && plural(returns, 'return')].filter(Boolean).join(' and ');
  return `${counts}, ${money(sum(standing.map((s) => dec(s.Total ?? 0))))} in all`;
}

function Records({ stayed, bookings, sales, stays, navigate }) {
  return html`${(stays || bookings.length > 0) && html`<${Panel} title=${stayed ? plural(stayed, 'booking') : 'Bookings'}><${DataTable} caption="Bookings" capped=${stayed > bookings.length && 'Search in "All bookings" to find the others.'} rows=${bookings} onOpen=${(b) => navigate('hotel-bill', { id: b.id })} openLabel="Open bill" empty=${{ title: 'No bookings' }} columns=${[
    numberColumn('Bill'), { key: 'Arrival', title: 'Arrived', type: 'date' }, { key: 'Departure', title: 'Left', type: 'date' }, { key: 'state', title: 'Status', value: (b) => BOOKING_STATUS[b.state]?.label ?? b.state }]} /><//>`}
  ${sales.length > 0 && html`<${Panel} title=${salesTitle(sales)}><${DataTable} caption="Sales" rows=${sales} columns=${[
    numberColumn('Sale'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'state', title: 'Status', value: saleState, render: (s) => (s.state === 'Voided' ? html`<${StatusTag} tone="bad">Voided<//>` : saleState(s)) }, { key: 'Total', title: 'Amount', type: 'money' }]} /><//>`}`;
}
