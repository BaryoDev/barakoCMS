import { html, Dialog, Stack, Row, Button, Facts, Panel, Loading, DataTable, useLoad, useState, money, sum, showDate, dec } from '../../../shell/kit.mjs';
import { customerIds } from '../commands/customers.mjs';
import { BOOKING_STATUS, flat, guestName, plural } from './common.mjs';
import { MergeDialog } from './customer-merge.mjs';
import { StatementDialog } from './customer-statement.mjs';

/** Everything of one person, also what was written under an entry that was merged into theirs. */
async function recordsOf(store, id) {
  const ids = await customerIds(store, id);
  const all = async (type) => (store.definition(type) ? (await Promise.all(ids.map((one) => store.list(type, { where: { Customer: one } })))).flat().map(flat) : []);
  const [bookings, sales] = await Promise.all([all('booking'), all('sale')]);
  return { bookings: bookings.sort((a, b) => (a.Arrival < b.Arrival ? 1 : -1)), sales: sales.sort((a, b) => (a.BusinessDate < b.BusinessDate ? 1 : -1)) };
}

export function CustomerView({ store, ctx, run, navigate, row: c, owes, close, change, onChanged }) {
  const [open, setOpen] = useState(null);
  const read = useLoad(() => recordsOf(store, c.id), [store, c.id]);
  const back = () => setOpen(null);
  if (open === 'merge') return html`<${MergeDialog} ...${{ store, ctx, run, keep: c }} onClose=${back} onDone=${() => { onChanged(); close(); }} />`;
  if (open === 'statement') return html`<${StatementDialog} ...${{ store, ctx, customer: c }} onClose=${back} />`;
  const mayMerge = store.can('transition', 'customer', 'Merge');
  return html`<${Dialog} open size="large" title=${guestName(c)} onClose=${close}><${Stack}>
    <${Row}>${change && html`<${Button} main onClick=${change}>Change the details<//>`}${store.definition('booking') && html`<${Button} icon="print" onClick=${() => setOpen('statement')}>Statement of account<//>`}${mayMerge && html`<${Button} onClick=${() => setOpen('merge')}>Merge with another entry<//>`}<//>
    <${Facts} items=${[['Company', c.Company], ['Phone', c.Phone], ['Email', c.Email], ['Address', c.Address], ['Nationality', c.Nationality], ['Birth date', c.BirthDate && showDate(c.BirthDate)], ['ID', [c.IdKind, c.IdNumber].filter(Boolean).join(' ')],
      ['Credit limit', c.CreditLimit === undefined || c.CreditLimit === null ? '' : money(c.CreditLimit, { currency: true })], ['Days to pay', c.DaysToPay === undefined || c.DaysToPay === null ? '' : plural(c.DaysToPay, 'day')], ['Notes', c.Notes]].filter(([, value]) => value).concat([['Owes on account', money(owes ?? 0, { currency: true })]])} />
    <${Loading} of=${read}>${() => html`<${Records} ...${read.value} navigate=${navigate} />`}<//>
  <//><//>`;
}

function Records({ bookings, sales, navigate }) {
  return html`<${Panel} title=${bookings.length ? plural(bookings.length, 'booking') : 'Bookings'}><${DataTable} caption="Bookings" rows=${bookings} onOpen=${(b) => navigate('hotel-bill', { id: b.id })} openLabel="Open bill" empty=${{ title: 'No bookings' }} columns=${[
    { key: 'Number', title: 'Bill' }, { key: 'Arrival', title: 'Arrived', type: 'date' }, { key: 'Departure', title: 'Left', type: 'date' }, { key: 'state', title: 'Status', value: (b) => BOOKING_STATUS[b.state]?.label ?? b.state }]} /><//>
  ${sales.length > 0 && html`<${Panel} title=${`${plural(sales.length, 'sale')}, ${money(sum(sales.filter((s) => s.state !== 'Voided').map((s) => dec(s.Total ?? 0))))} in all`}><${DataTable} caption="Sales" rows=${sales} columns=${[
    { key: 'Number', title: 'Sale' }, { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'Total', title: 'Amount', type: 'money' }]} /><//>`}`;
}
