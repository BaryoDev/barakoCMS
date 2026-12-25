import { html, Stack, SheetRows, addDays, dec, money, showDate } from '../../../shell/kit.mjs';
import { PaperTable } from './paper-table.mjs';
import { GIVEN_BACK, accountOf, below, guestName, paidBy, paymentName, numberColumn } from './common.mjs';
import { Signatures } from './signatures.mjs';

const lineColumns = (first) => [first, { key: 'description', title: 'What' }, { key: 'qty', title: 'Qty', type: 'qty' }, { key: 'price', title: 'Price', type: 'money' }, { key: 'total', title: 'Amount', type: 'money', total: true }];
const day = { key: 'date', title: 'Day', type: 'date' };
const Part = ({ title, rows, columns }) => rows.length > 0 && html`<div><strong>${title}</strong><${PaperTable} rows=${rows} columns=${columns} /></div>`;

const inside = (p) => !p.isExtraGuests && html`<div key=${p.id}><strong>${p.description}</strong>${p.guestsIncluded ? `, for ${p.guestsIncluded} guests` : ''}${p.inclusions && html`<p style=${{ whiteSpace: 'pre-line' }}>${p.inclusions}</p>`}</div>`;

const days = ({ from, to }) => (from === to ? showDate(from) : `${showDate(from)} to ${showDate(to)}`);
const hasRooms = (paper) => !paper.eventDates || paper.booking.Arrival !== paper.eventDates.from || paper.booking.Departure > addDays(paper.eventDates.to, 1);

/** What the hotel and the customer agree on for an event, with every payment so far. */
export function EventPaper({ paper }) {
  const { booking: b, customer: c, totals: t } = paper;
  const account = accountOf(paper.payments);
  const included = paper.packages.reduce((n, p) => n + (p.isExtraGuests ? 0 : Number(p.guestsIncluded ?? 0)), 0);
  const extra = paper.packages.reduce((n, p) => n + (p.isExtraGuests ? Number(p.qty) : 0), 0);
  return html`<${Stack}>
    <${SheetRows} rows=${[['Customer', guestName(c) || b.GuestName, 'strong'], c?.Company && ['Company', c.Company], ['Contact', [c?.Phone || b.Phone, c?.Email].filter(Boolean).join(', ') || '-'], c?.Address && ['Address', c.Address],
      ['Event', paper.eventName || '-'], paper.eventDates && ['Date of the event', days(paper.eventDates)], hasRooms(paper) && ['Stay', days({ from: b.Arrival, to: b.Departure })], ['Guests', String(included + extra || paper.guests)],
      included > 0 && ['Guests in the package price', String(included)], extra > 0 && ['Extra guests', String(extra)]]} />
    ${paper.packages.some((p) => !p.isExtraGuests) && html`<div><strong>What is in the package</strong>${paper.packages.map(inside)}</div>`}
    <${Part} title="Packages" rows=${[...paper.packages].sort((a, b) => Number(a.isExtraGuests) - Number(b.isExtraGuests))} columns=${lineColumns(day)} />
    <${Part} title="Function rooms" rows=${paper.functionRooms} columns=${lineColumns(day)} />
    <${Part} title="Other charges" rows=${paper.others} columns=${lineColumns(day)} />
    <${Part} title="Payments" rows=${paper.payments} columns=${[{ key: 'BusinessDate', title: 'Day', type: 'date' }, numberColumn('Number'), { key: 'Kind', title: 'What', value: paymentName }, { key: 'MethodKind', title: 'Paid by', value: paidBy },
      { key: 'Amount', title: 'Amount', type: 'money', value: (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : p.Amount) }]} />
    <${SheetRows} rows=${[['Total', money(t.charges), 'strong'], ['Paid', money(dec(t.paid).sub(account.charged))], !account.charged.isZero() && ['Charged to account', money(account.charged)], !dec(t.depositHeld).isZero() && ['Deposit held', money(t.depositHeld)], [below(t.balance) ? 'To give back' : 'Left to pay', money(dec(t.balance).abs()), 'strong']]} />
    ${paper.terms && html`<div><strong>Terms</strong><p style=${{ whiteSpace: 'pre-line' }}>${paper.terms}</p></div>`}
    <${Signatures} names=${['Customer', 'For the hotel']} />
  <//>`;
}
