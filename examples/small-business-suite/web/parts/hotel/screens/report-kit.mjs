import { html, Screen, Stack, Loading, DateRange, DateInput, Button, Tabs, PrintSheet, SheetRows, Dialog, KeyFigure, KeyFigures, useLoad, useKept, useState, showDate, money } from '../../../shell/kit.mjs';
import { CommandError } from '../../../engine/errors.mjs';
import { PaperTable } from './paper-table.mjs';
import { flat } from './common.mjs';
import { ListTable } from './list-table.mjs';
import { useCopyMark, withCopy } from './printed.mjs';
import { monthSoFar, useReportDay, useReportRange } from '../../shared/report-days.mjs';

/** A list that is too long shows no figures at all. Fewer days help only when more than one was chosen. */
async function readable(load, range) {
  const refuse = () => { throw new CommandError(`There are too many entries to add up, so no figures are shown.${range && range.from < range.to ? ' Choose fewer days.' : ''}`); };
  const value = await load().catch((error) => { if (error.cutOff && !error.onDevice) refuse(); throw error; });
  return value.capped ? refuse() : value;
}

/** The days of a list that is no report: this month, or today, until others are chosen. For a report see useReportRange and useReportDay. */
export const useDays = (ctx) => useKept('days', () => monthSoFar(ctx));
export const useDay = (ctx) => useKept('day', ctx.businessDate);

/** The paper for any report. With `sizes` the size is asked first; children is a function of it. copyOf { id, stamp } is for a paper that says COPY the second time. */
export function ReportPrint({ store, ctx, name, title, number, sizes, copyOf = null, onClose, children }) {
  const [size, setSize] = useState(sizes ? '' : 'A4');
  const { value: business } = useLoad(async () => (await store.list('business')).map(flat)[0] ?? null, [store]);
  const mark = useCopyMark(ctx, name, copyOf);
  if (!size) {
    return html`<${Dialog} open title="Which paper?" size="small" onClose=${onClose}><${Stack} tight>
      <${Button} big icon="print" onClick=${() => setSize('A4')}>Full page<//><${Button} big icon="print" onClick=${() => setSize('80mm')}>Small roll<//>
    <//><//>`;
  }
  const head = { name: business?.Name ?? ctx.tenant.name, address: business?.Address ?? ctx.tenant.address };
  return html`<${PrintSheet} name=${name} open onClose=${onClose} size=${size} title=${title} number=${withCopy(number, mark)} business=${head}>${children(size)}<p style=${{ textAlign: 'right' }}>Printed by ${ctx.user.name}</p><//>`;
}

/**
 * One report: choose the days, see the figures, open a row, print or save.
 * load(store, options, ctx) is the report. figures(value) gives [{ label, value, type, note, onPaper }], where onPaper is a line under the figure on the print. Either columns and rows (both functions of
 * the value and of what the filters chose), or tabs [{ id, title, columns, rows, onOpen }] for more than one table. paper is a shorter list of column keys for the print, or a function of the value that gives other columns.
 */
export function ReportScreen({ store, ctx, title, intro, name, load, by = 'range', figures, children, tabs, extra, filters, print, ...only }) {
  const [range, setRange, rangeNote] = useReportRange(ctx);
  const [day, setDay, dayNote] = useReportDay(ctx);
  const [tab, setTab] = useKept('tab', tabs?.[0].id ?? 'only');
  const [printing, setPrinting] = useState(false);
  const [chosen, setChosen] = useKept('chosen', {});
  const options = { ...(by === 'range' ? range : { date: day }), ...chosen };
  const ready = by === 'range' ? range.from && range.to && range.from <= range.to : Boolean(day);
  const asked = JSON.stringify(options);
  const read = useLoad(async () => (ready ? { ...await readable(async () => load(store, options, ctx), by === 'range' && range), asked } : null), [store, asked]);
  const value = read.value;
  const table = tabs?.find((t) => t.id === tab) ?? only;
  const list = value ? (table.rows ?? ((v) => v.rows))(value, chosen) : [];
  const columns = value ? table.columns(value) : [];
  const paper = !value ? [] : typeof table.paper === 'function' ? table.paper(value) : table.paper ? columns.filter((c) => table.paper.includes(c.key)) : columns;
  const top = value && figures ? figures(value) : [];
  const when = by === 'range' ? `${showDate(range.from)} to ${showDate(range.to)}` : showDate(day);
  const paperOf = print ?? ((p) => html`<${ReportPrint} name=${name} ...${p} />`);
  const body = () => html`<${ListTable} key=${tab} file=${`${name}${tabs ? `-${tab}` : ''}-${by === 'range' ? `${range.from}-to-${range.to}` : day}`} caption=${table.title ?? title} columns=${columns} rows=${list} onOpen=${table.onOpen} openLabel=${table.openLabel} sort=${table.sort}
    empty=${table.empty ?? { title: 'Nothing on these days', body: 'Choose other days to see more.' }} />`;
  return html`<${Screen} title=${title} sub=${intro} more=${html`<${Button} icon="print" disabled=${value?.asked !== asked} onClick=${() => setPrinting(true)}>Print<//>`}>
    ${by === 'range' ? html`<${DateRange} value=${range} onValue=${setRange} label="Days" />` : html`<${DateInput} label="Day" buttons value=${day} onValue=${setDay} />`}
    ${by === 'range' ? rangeNote : dayNote}
    ${filters?.({ chosen, value, set: (patch) => setChosen({ ...chosen, ...patch }) })}
    <${Loading} of=${read}>${() => value && html`<${Stack}>
      ${top.length > 0 && html`<${KeyFigures} label=${title}>${top.map((f) => html`<${KeyFigure} key=${f.label} ...${f} />`)}<//>`}
      ${children?.(value)}
      ${tabs ? html`<${Tabs} label=${title} value=${tab} onValue=${setTab} tabs=${tabs.map((t) => ({ id: t.id, title: t.title, count: t.count?.(value) }))}>${body()}<//>` : body()}
    <//>`}<//>
    ${printing && paperOf({ store, ctx, title: tabs ? `${title}: ${table.title.toLowerCase()}` : title, onClose: () => setPrinting(false), children: () => html`<${Stack}>
      <${SheetRows} rows=${[['Days', when], ...top.flatMap((f) => [[f.label, f.type === 'money' ? money(f.value) : String(f.value)], f.onPaper && [...f.onPaper, 'note']])]} />
      <${PaperTable} columns=${paper} rows=${list} />
      ${extra?.(value)}
    <//>` })}
  <//>`;
}
