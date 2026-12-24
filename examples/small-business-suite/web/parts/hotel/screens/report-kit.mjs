import { html, Screen, Stack, Loading, DateRange, DateInput, Button, CsvExport, DataTable, PrintSheet, SheetTable, SheetRows, Notice, Dialog, KeyFigure, KeyFigures, useLoad, useState, showDate, money } from '../../../shell/kit.mjs';
import { flat } from './common.mjs';

// The dates last looked at, so that going from one report to the next keeps them.
const kept = { range: null, day: null };

export function useDays(ctx) {
  const [range, setRange] = useState(kept.range ?? { from: `${ctx.businessDate.slice(0, 8)}01`, to: ctx.businessDate });
  return [range, (next) => { kept.range = next; setRange(next); }];
}
export function useDay(ctx, first) {
  const [day, setDay] = useState(first ?? kept.day ?? ctx.businessDate);
  return [day, (next) => { kept.day = next; setDay(next); }];
}

/** The paper for any report. With `sizes` the size is asked first; children is a function of it. */
export function ReportPrint({ store, ctx, name, title, number, sizes, onClose, children }) {
  const [size, setSize] = useState(sizes ? '' : 'A4');
  const { value: business } = useLoad(async () => (await store.list('business')).map(flat)[0] ?? null, [store]);
  if (!size) {
    return html`<${Dialog} open title="Which paper?" size="small" onClose=${onClose}><${Stack} tight>
      <${Button} big icon="print" onClick=${() => setSize('A4')}>Full page<//><${Button} big icon="print" onClick=${() => setSize('80mm')}>Small roll<//>
    <//><//>`;
  }
  const head = { name: business?.Name ?? ctx.tenant.name, address: business?.Address ?? ctx.tenant.address };
  return html`<${PrintSheet} name=${name} open onClose=${onClose} size=${size} title=${title} number=${number} business=${head}>${children(size)}<//>`;
}

/**
 * One report: choose the days, see the figures, open a row, print or save.
 * load(store, options, ctx) is the report. figures(value) gives [{ label, value, type, note }]. columns may be a function of the value.
 */
export function ReportScreen({ store, ctx, title, intro, name, load, by = 'range', figures, columns, rows = (v) => v.rows, onOpen, empty, sort, children }) {
  const [range, setRange] = useDays(ctx);
  const [day, setDay] = useDay(ctx);
  const [printing, setPrinting] = useState(false);
  const options = by === 'range' ? range : { date: day };
  const ready = by === 'range' ? range.from && range.to && range.from <= range.to : Boolean(day);
  const read = useLoad(() => (ready ? load(store, options, ctx) : null), [store, JSON.stringify(options)]);
  const value = read.value;
  const list = value ? rows(value) : [];
  const shown = typeof columns === 'function' ? columns(value) : columns;
  const top = value && figures ? figures(value) : [];
  const when = by === 'range' ? `${showDate(range.from)} to ${showDate(range.to)}` : showDate(day);
  return html`<${Screen} title=${title} sub=${intro}
    more=${html`<${Button} icon="print" disabled=${!value} onClick=${() => setPrinting(true)}>Print<//><${CsvExport} name=${`${name}-${by === 'range' ? `${range.from}-to-${range.to}` : day}`} columns=${shown} rows=${list} capped=${value?.capped} />`}>
    ${by === 'range' ? html`<${DateRange} value=${range} onValue=${setRange} label="Days" />` : html`<${DateInput} label="Day" buttons value=${day} onValue=${setDay} />`}
    <${Loading} of=${read}>${() => value && html`<${Stack}>
      ${top.length > 0 && html`<${KeyFigures} label=${title}>${top.map((f) => html`<${KeyFigure} key=${f.label} ...${f} />`)}<//>`}
      ${children?.(value)}
      <${DataTable} caption=${title} columns=${shown} rows=${list} capped=${value.capped} onOpen=${onOpen} sort=${sort} empty=${empty ?? { title: 'Nothing on these days', body: 'Choose other days to see more.' }} />
    <//>`}<//>
    ${printing && html`<${ReportPrint} name=${name} store=${store} ctx=${ctx} title=${title} onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Days', when], ...top.map((f) => [f.label, f.type === 'money' ? money(f.value) : String(f.value)])]} />
      ${value.capped && html`<${Notice} tone="wait">This list was cut off. Choose fewer days.<//>`}
      <${SheetTable} columns=${shown} rows=${list} totals=${!value.capped} />
    <//>`}<//>`}
  <//>`;
}
