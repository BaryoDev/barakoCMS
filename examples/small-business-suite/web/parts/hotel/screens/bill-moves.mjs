import { html, Panel, addDays, money, sum } from '../../../shell/kit.mjs';
import { dayText, daysText } from './common.mjs';

const WHY = {
  list: 'Price of the list of today.', gone: 'This night is no longer booked, so it comes off the bill.', new: 'New night, at the usual price of the list.',
  posted: 'Stays on this day, because it is in the books already.', till: 'Stays on this day, because it was charged at the till.',
  'no day': 'Stays on this day, because its day is not part of the new dates. Void it, or charge it for another day.',
};
const NAMED = ['posted', 'till', 'no day'];
const isNext = (day, before) => (day === null || before === null ? day === before : day === addDays(before, 1));

/** Nights that follow each other and read the same are one row: three nights in room 101, not three rows. */
export function joined(rows) {
  const groups = [];
  for (const row of rows) {
    const same = row.number !== null && groups.find((g) => ['room', 'description', 'was', 'now', 'why'].every((name) => g.last[name] === row[name])
      && g.last.number + 1 === row.number && isNext(row.from, g.last.from) && isNext(row.to, g.last.to));
    if (same) Object.assign(same, { last: row, rows: [...same.rows, row] });
    else groups.push({ first: row, last: row, rows: [row] });
  }
  return groups;
}

const span = (first, last) => (first === last ? dayText(first) : daysText(first, last));
const title = ({ first, last }) => `${first.description}${first.number === null ? '' : first === last ? `, night ${first.number}` : `, nights ${first.number} to ${last.number}`}`;

function moveText({ first, last }) {
  if (NAMED.includes(first.why)) return `${dayText(first.from)}. ${WHY[first.why]}`;
  const was = first.from && span(first.from, last.from);
  const now = first.to && span(first.to, last.to);
  const days = was && now && was !== now ? `Was ${was}, now ${now}.` : `${now ?? was}.`;
  return [days, WHY[first.why] ?? (was === now ? 'Stays as it is.' : 'Goes along.')].join(' ');
}

const line = { display: 'flex', justifyContent: 'space-between', gap: 'calc(var(--gap) * 2)', padding: '8px 0' };
const amount = { textAlign: 'right', whiteSpace: 'nowrap', fontVariantNumeric: 'tabular-nums' };
const small = { display: 'block', color: 'var(--muted)' };

/** What a change of dates does, charge by charge: where each one goes, what it comes to and why. */
export function Moves({ rows }) {
  if (!rows?.length) return null;
  return html`<${Panel} title="What changes"><ul aria-label="What changes" style=${{ listStyle: 'none', margin: 0, padding: 0 }}>${joined(rows).map((g, i) => {
    const [was, now] = ['was', 'now'].map((name) => sum(g.rows.map((r) => r[name] ?? 0)));
    return html`<li key=${i} style=${{ ...line, borderTop: i > 0 ? '1px solid var(--line)' : 'none' }}>
      <span>${title(g)}<span style=${small}>${moveText(g)}</span></span>
      <span style=${amount}>${money(now)}${!was.eq(now) && html`<span style=${small}>was ${money(was)}</span>`}</span></li>`;
  })}</ul><//>`;
}
