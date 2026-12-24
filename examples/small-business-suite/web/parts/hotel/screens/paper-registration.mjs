import { html, Stack, SheetRows, money, showDate, showTime } from '../../../shell/kit.mjs';
import { PaperTable } from './paper-table.mjs';
import { guestName, plural } from './common.mjs';
import { Signatures } from './signatures.mjs';

const BLANK = '____________________';
const CUT = { borderTop: '1px dashed #000', marginTop: '32px', paddingTop: '16px' };

/** What the guest signs on arriving: who they are, each room with its nights and price, the house rules, and a slip to tear off. */
export function RegistrationPaper({ card }) {
  const { booking: b, customer: c, rooms } = card;
  const came = card.checkedInAt ? showTime(card.checkedInAt) : BLANK;
  return html`<${Stack}>
    <${SheetRows} rows=${[
      ['Guest', guestName(c) || b.GuestName, 'strong'], ['Address', c?.Address || BLANK], ['Phone', c?.Phone || b.Phone || BLANK], ['Email', c?.Email || BLANK], ['Company', c?.Company || BLANK], ['Nationality', c?.Nationality || BLANK],
      ['ID shown', card.idShown || [c?.IdKind, c?.IdNumber].filter(Boolean).join(' ') || BLANK], ['Guests', [plural(b.Adults, 'adult'), b.Children ? plural(b.Children, 'child', 'children') : ''].filter(Boolean).join(', ')], ['Checked in', came], ['Received by', card.printedBy]]} />
    <${PaperTable} totals=${false} rows=${rooms} columns=${[{ key: 'code', title: 'Room' }, { key: 'type', title: 'Type' }, { key: 'from', title: 'In', value: (r) => showDate(r.from, 'short') }, { key: 'to', title: 'Out', value: (r) => showDate(r.to, 'short') }, { key: 'nights', title: 'Nights', type: 'number' },
      { key: 'price', title: 'Price', value: (r) => (r.price === null ? r.prices.map((p) => `${showDate(p.night, 'short')}: ${money(p.price)}`).join(', ') : money(r.price)) }, { key: 'extras', title: 'Extras', type: 'money' }, { key: 'total', title: 'Total', type: 'money' }]} />
    <${SheetRows} rows=${[['Total for the rooms', money(card.total), 'strong'], card.business?.CheckOutTime && ['Check-out time', card.business.CheckOutTime]]} />
    ${card.houseRules && html`<div><strong>House rules</strong><p style=${{ whiteSpace: 'pre-line' }}>${card.houseRules}</p></div>`}
    <${Signatures} names=${['Guest', 'Front desk']} />
    <div style=${CUT}><${SheetRows} rows=${[['Bill', b.Number], ['Guest', guestName(c) || b.GuestName], ['Room', rooms.map((r) => r.code).join(', ')], ['Date and time', came]]} /></div>
  <//>`;
}
