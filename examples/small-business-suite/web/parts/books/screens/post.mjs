import { html, Screen, Button, Columns, DataTable, DateInput, Empty, Loading, Notice, Panel, Row, Stack, useAction, useLoad, useState, useToast, addDays, isDay, money, monthStart, showDate, sum } from '../../../shell/kit.mjs';
import { keepBalances, useKeeping } from '../../shared/keep-balances.mjs';
import { plural, useChart } from './common.mjs';
import { daysLeft, draftDay, draftLines, postWholeDay } from './posting.mjs';

const php = (value) => money(value, { currency: true });
export const NOTHING = (day) => ({ title: `Nothing new to post for ${showDate(day)}`, detail: 'The books already hold everything of that day.' });

const MOST_WARNINGS = 5;
/** A message with what the parts had to say about the days. */
const telling = ({ title, detail }, warnings) => ({ title, detail: [detail, ...warnings.slice(0, MOST_WARNINGS), warnings.length > MOST_WARNINGS && `And ${warnings.length - MOST_WARNINGS} more like these.`].filter(Boolean).join(' ') });

/** Posts one day after another and stops at the first that is refused. Nothing new is news, not a fault. */
export async function postDays(run, toast, days, { store, ctx } = {}) {
  let entries = 0;
  const warnings = [];
  for (const date of days) {
    const { result, nothing } = await run(postWholeDay, { date }, days.length > 1 ? {} : { saved: (r) => (r.nothing ? null : telling({ title: `${showDate(date)} is in the books`, detail: `Posted from ${r.result.parts.join(' and ')}.` }, r.result.warnings)) });
    warnings.push(...result.warnings);
    if (!nothing) entries += result.entries;
  }
  if (store) keepBalances(store, ctx);
  if (entries === 0) toast.info(telling(days.length === 1 ? NOTHING(days[0]) : { title: 'Nothing new to post' }, warnings));
  else if (days.length > 1) toast.good(telling({ title: `${plural(days.length, 'day')} posted`, detail: `${plural(entries, 'journal entry', 'journal entries')}, from ${showDate(days[0], 'short')} to ${showDate(days.at(-1), 'short')}.` }, warnings));
}

const leftColumns = [
  { key: 'date', title: 'Day', value: (row) => row.date, render: (row) => showDate(row.date) }, { key: 'parts', title: 'From', value: (row) => row.parts.join(', ') }, { key: 'total', title: 'Amount', type: 'money' },
];
const lineColumns = [{ key: 'account', title: 'Account', wrap: true }, { key: 'debit', title: 'Debit', type: 'money', total: true }, { key: 'credit', title: 'Credit', type: 'money', total: true }];

function DayPreview({ read, nameOf }) {
  return html`<${Loading} of=${read}>${() => (read.value.length === 0 ? html`<${Empty} icon="check" title="Nothing new to post" body="The books already hold everything of this day." />` : html`<${Stack}>
    <p>From ${read.value.map((entry) => `${entry.title}, ${php(entry.total)}`).join(' and ')}.</p>
    ${read.value.filter((entry) => entry.problem).map((entry) => html`<${Notice} key=${entry.part} tone="bad" title=${`${entry.title} cannot be posted`}>${entry.problem}<//>`)}
    <${DataTable} caption="What will be posted" columns=${lineColumns} rows=${draftLines(read.value, nameOf)} rowKey=${(row) => row.code} phone="scroll" />
  <//>`)}<//>`;
}

const ClosedDays = ({ days }) => html`<${Notice} tone="bad" title=${`${plural(days.length, 'day')} in a closed month cannot be posted`}>
  ${days.map((row) => `${showDate(row.date)}, ${php(row.total)}`).join('; ')}. The owner reopens the month in Close a month, then they can be posted.<//>`;

/** The end of a day: everything the parts recorded goes to the books with one button. */
export function PostScreen({ store, ctx, run }) {
  const [day, setDay] = useState(ctx.businessDate);
  const { nameOf } = useChart(store);
  const toast = useToast();
  const one = useAction();
  const all = useAction();
  const from = monthStart(addDays(monthStart(ctx.businessDate), -1));
  const left = useLoad(() => daysLeft(store, { from, to: ctx.businessDate }, ctx), [store, ctx.businessDate]);
  useKeeping(store, ctx, left.value);
  const draft = useLoad(() => (isDay(day) ? draftDay(store, day, ctx) : []), [store, day]);
  const days = (left.value ?? []).filter((row) => !row.closed);
  const late = (left.value ?? []).filter((row) => row.closed);
  return html`<${Screen} title="Post the day" sub="Puts the day's sales, payments, billings and costs in the books. Pressing it again posts only what is new."
    main=${html`<${Button} main big busy=${one.busy} disabled=${!isDay(day) || all.busy} onClick=${() => one.go(() => postDays(run, toast, [day], { store, ctx }))}>Post the day<//>`}>
    <${Columns} min=${360}>
      <${Panel} title="The day to post"><${Stack}>
        <${DateInput} label="Day" buttons max=${ctx.businessDate} value=${day} onValue=${setDay} />
        ${draft.value || draft.error || draft.loading ? html`<${DayPreview} read=${draft} nameOf=${nameOf} />` : null}
      <//><//>
      <${Panel} title="Days not in the books yet"><${Loading} of=${left}>${() => html`<${Stack}>
        ${days.length > 1 && html`<${Row}><${Button} busy=${all.busy} disabled=${one.busy} onClick=${() => all.go(() => postDays(run, toast, days.map((row) => row.date), { store, ctx }))}>Post all ${days.length} days<//><//>`}
        ${days.length === 0 ? html`<${Notice} tone="good" title=${late.length ? 'Every day of the open months is posted' : 'Every day is posted'}>Checked from ${showDate(from)}. A change made later brings its day back here.<//>`
          : html`<${DataTable} caption="Days not in the books yet" columns=${leftColumns} rows=${days} rowKey=${(row) => row.date} onOpen=${(row) => { setDay(row.date); window.scrollTo(0, 0); }} openLabel="Look at" />
            <p class="hint">${plural(days.length, 'day')}, ${php(sum(days.map((row) => row.total)))} in all. Checked from ${showDate(from)}.</p>`}
        ${late.length > 0 && html`<${ClosedDays} days=${late} />`}
      <//>`}<//><//>
    <//>
  <//>`;
}
