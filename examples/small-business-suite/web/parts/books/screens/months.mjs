import { html, Screen, Button, DataTable, Dialog, Empty, Loading, Notice, Panel, Row, Select, Stack, StatusTag, useAction, useConfirm, useLoad, useState, useToast, showDate } from '../../../shell/kit.mjs';
import { monthOf } from '../ledger.mjs';
import { closeMonth, closeYear, reopenMonth } from '../commands.mjs';
import { months } from '../reports.mjs';
import { lastDayOf, monthName, plural } from './common.mjs';
import { daysLeft } from './posting.mjs';
import { postDays } from './post.mjs';

/** The oldest month that is over and still open, with the days of it that are not in the books. */
async function readMonths(store, ctx) {
  const { rows, capped } = await months(store);
  const now = monthOf(ctx.businessDate);
  const next = rows.find((row) => !row.closed && row.period < now)?.period ?? null;
  const left = next ? await daysLeft(store, { from: `${next}-01`, to: lastDayOf(next) }, ctx) : [];
  return { rows: [...rows].reverse(), next, left, last: rows.findLast((row) => row.closed)?.period ?? null, years: [...new Set(rows.map((row) => row.period.slice(0, 4)))].filter((year) => year < now.slice(0, 4)).reverse(), now, capped };
}

/** A day of the last closed month that was sold or changed after it was closed. The reports of that month are short of it. */
function ClosedWithout({ store, ctx, last }) {
  const { value } = useLoad(() => (last ? daysLeft(store, { from: `${last}-01`, to: lastDayOf(last) }, ctx) : []), [store, last]);
  if (!value?.length) return null;
  const name = monthName(last);
  return html`<${Notice} tone="bad" title=${`${plural(value.length, 'day')} of ${name} not in the books, and ${name} is closed`}>
    ${value.map((day) => `${showDate(day.date)}, from ${day.parts.join(' and ')}`).join('; ')}. The owner reopens ${name}, the days are posted, and it is closed again.<//>`;
}

const LeftList = ({ days, onOpen }) => html`<ul>${days.map((day) => html`<li key=${day.date}><${Button} quiet onClick=${() => onOpen(day.date)}>${showDate(day.date)}, from ${day.parts.join(' and ')}<//></li>`)}</ul>`;

function NextMonth({ value, act, post, close, navigate }) {
  const { next, left } = value;
  if (!next) return html`<${Notice} tone="good" title="No month is waiting to be closed">A month can be closed once it is over.<//>`;
  const name = monthName(next);
  if (left.length === 0) {
    return html`<${Panel} title=${`Close ${name}`}><${Stack}>
      <${Notice} tone="good" title=${`Every day of ${name} is in the books`}>Look at the trial balance, then close the month.<//>
      <${Row}><${Button} main busy=${act.busy} onClick=${() => close(next)}>Close ${name}<//><${Button} onClick=${() => navigate('reports-trial-balance')}>Look at the trial balance<//><//>
    <//><//>`;
  }
  return html`<${Panel} title=${`Close ${name}`}><${Stack}>
    <${Notice} tone="wait" title=${`${plural(left.length, 'day')} of ${name} not in the books yet`}>Post them first, or the month closes without them.<//>
    <${LeftList} days=${left} onOpen=${() => navigate('books-post')} />
    <${Row}><${Button} main busy=${act.busy} onClick=${() => post(left.map((day) => day.date))}>Post ${left.length === 1 ? 'this day' : `these ${left.length} days`}<//><${Button} quiet onClick=${() => close(next)}>Close without them<//><//>
  <//><//>`;
}

function YearDialog({ years, run, onClose }) {
  const [year, setYear] = useState(years[0]);
  const act = useAction();
  const close = () => act.go(async () => {
    await run(closeYear, { year }, { saved: { title: `The income and expenses of ${year} are closed`, detail: 'What the year earned is now in retained earnings.' } });
    onClose();
  });
  return html`<${Dialog} open title="Close a year" size="small" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//><${Button} main busy=${act.busy} onClick=${close}>Close the year ${year}<//>`}>
    <p>This moves the income and expenses of the year to retained earnings, with an entry on 31 December. Do it before December is closed.</p>
    <${Select} label="Year" value=${year} onValue=${setYear} options=${years} />
  <//>`;
}

export function MonthsScreen({ store, ctx, run, navigate }) {
  const read = useLoad(() => readMonths(store, ctx), [store, ctx.businessDate]);
  const [closingYear, setClosingYear] = useState(false);
  const act = useAction();
  const ask = useConfirm();
  const toast = useToast();
  const close = async (period) => {
    const december = period.endsWith('-12') ? ` Close the year ${period.slice(0, 4)} first if you have not.` : '';
    const yes = await ask({ title: `Close ${monthName(period)}?`, body: `After this nothing can be posted, changed or voided in ${monthName(period)}. The owner can reopen it.${december}`, confirmLabel: `Close ${monthName(period)}` });
    if (yes) await act.go(() => run(closeMonth, { period }, { saved: { title: `${monthName(period)} is closed`, detail: 'It takes no more entries.' } }));
  };
  const reopen = async (period) => {
    const yes = await ask({ title: `Reopen ${monthName(period)}?`, body: 'Entries can be dated in it again. Close it again when you are done.', confirmLabel: 'Reopen the month', danger: true, reason: 'Why is it reopened?' });
    if (yes) await act.go(() => run(reopenMonth, { period, note: yes.reason }, { saved: { title: `${monthName(period)} is open again`, detail: 'Close it again when you are done.' } }));
  };
  const columns = ({ last, now }) => [
    { key: 'period', title: 'Month', render: (row) => monthName(row.period) }, { key: 'entries', title: 'Entries', type: 'number' },
    { key: 'closed', title: 'Status', value: (row) => (row.closed ? 'Closed' : 'Open'), render: (row) => (row.closed ? html`<${StatusTag} icon="lock">Closed<//>` : row.period === now ? html`<${StatusTag} tone="info">Still running<//>` : html`<${StatusTag} tone="wait">Open<//>`) },
    { key: 'closedBy', title: 'Closed by' },
    { key: 'act', title: '', sort: false, value: () => '', render: (row) => row.period === last && store.can('transition', 'periodClose', 'Reopen') && html`<${Button} aria-label=${`Reopen ${monthName(row.period)}`} busy=${act.busy} onClick=${() => reopen(row.period)}>Reopen<//>` },
  ];
  return html`<${Screen} title="Close a month" sub="A closed month takes no more entries, so the reports you gave out stay true."
    more=${read.value?.years.length > 0 && html`<${Button} onClick=${() => setClosingYear(true)}>Close a year<//>`}>
    <${Loading} of=${read}>${(({ value }) => (value.rows.length === 0 ? html`<${Empty} title="The books are still empty" body="Months appear here once there are entries." />` : html`<${Stack}>
      <${ClosedWithout} ...${{ store, ctx }} last=${value.last} />
      <${NextMonth} ...${{ value, act, close, navigate }} post=${(days) => act.go(() => postDays(run, toast, days))} />
      <${Panel} title="Months"><${DataTable} caption="Months" columns=${columns(value)} rows=${value.rows} rowKey=${(row) => row.period} capped=${value.capped} /><//>
    <//>`))}<//>
    ${closingYear && html`<${YearDialog} ...${{ run }} years=${read.value.years} onClose=${() => setClosingYear(false)} />`}
  <//>`;
}
