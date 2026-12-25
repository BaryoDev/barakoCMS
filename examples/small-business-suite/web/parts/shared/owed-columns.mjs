import { html, dec, money, showDate } from '../../shell/kit.mjs';

const AGES = [['notDue', 'Not due'], ['days30', '1 to 30 late'], ['days60', '31 to 60'], ['days90', '61 to 90'], ['over90', 'Over 90']];
const NAME = { key: 'name', title: 'Customer', wrap: true, value: (row) => [row.name, row.phone].filter(Boolean).join(', ') };
const LIMIT = { key: 'limit', title: 'Credit limit', type: 'money' };
// Most ages are empty, and a zero in each would hide the few that count.
const amounts = (totals, wanted) => wanted.map(([key, title]) => ({ key, title, type: 'money', total: totals?.[key] ?? true, ...(key !== 'owed' && { value: (row) => row[key] || null }) }));
const under = (key, more) => (row) => (row[key] === null ? '' : html`${money(row[key])}${more(row) && html`<span class="hint" style=${{ display: 'block', whiteSpace: 'normal' }}>${more(row)}</span>`}`);
const leftText = ({ left }) => (dec(left).cmp(dec(0)) < 0 ? `${money(dec(left).neg())} over` : `${money(left)} left`);

/** What customers owe, on a screen. The room is for the amounts, so what goes with one stands below it. */
export function owedColumns(totals) {
  const [owed, ...ages] = amounts(totals, [['owed', 'Owed'], ...AGES]);
  return [
    NAME, { ...LIMIT, render: under('limit', leftText) },
    { ...owed, render: under('owed', (row) => row.due && `due ${showDate(row.due, 'plain')}`) }, ...ages,
  ];
}

/** The same on paper, which has room for all of it. */
export const owedPaper = () => [
  NAME, LIMIT, { key: 'left', title: 'Left of it', type: 'money' },
  ...amounts(null, [['charged', 'Charged'], ['paid', 'Paid'], ['owed', 'Owed']]), { key: 'due', title: 'Oldest due', type: 'date' }, ...amounts(null, AGES),
];
