import { html, Screen, Panel, Stack, Columns, Button, Loading, Notice, DataTable, Select, TextInput, Form, useForm, useLoad, useState, money, showDate, showTime } from '../../../shell/kit.mjs';
import { openShift } from '../commands.mjs';
import { shiftReport } from '../reports.mjs';
import { plural, said, useLists, useRows, useShift } from './common.mjs';
import { CashCount, countGiven, countTotal } from './cash-count.mjs';
import { CloseShift } from './shift-close.mjs';
import { MoneySheet, cashRows, meansName, overShortWords, paymentColumns } from './money-report.mjs';
import { ReportPrint } from './report-kit.mjs';
import { Sums } from './sums.mjs';

export function Shift({ store, ctx, run, navigate, params }) {
  const { shift, loading } = useShift(store, ctx);
  const past = useRows(store, 'shift', { state: 'Closed', limit: 400 });
  const shown = params.id ?? shift?.id;
  if (loading && !shift) return html`<${Screen} title="Shift"><p class="waiting" role="status">Getting the shift...</p><//>`;
  if (!shown) return html`<${OpenShift} key=${past.loading ? 'wait' : 'ready'} ...${{ store, ctx, run, past: past.rows, navigate }} />`;
  return html`<${OneShift} key=${shown} ...${{ store, ctx, run, navigate, id: shown, past: past.rows, current: shift }} />`;
}

function PastShifts({ rows, navigate }) {
  return html`<${Panel} title="Earlier shifts"><${DataTable} caption="Earlier shifts" rows=${rows} sort="-Number" pageSize=${20} onOpen=${(s) => navigate('hotel-shift', { id: s.id })}
    empty=${{ title: 'No closed shifts yet' }} columns=${[
      { key: 'Number', title: 'Shift' }, { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'OpenedAt', title: 'Opened', type: 'datetime' }, { key: 'ClosedAt', title: 'Closed', type: 'datetime' },
      { key: 'CountedCash', title: 'Cash counted', type: 'money' }, { key: 'OverShort', title: 'Over or short', type: 'money' }]} /><//>`;
}

function OpenShift({ store, ctx, run, past, navigate }) {
  const last = [...past].sort((a, b) => (a.ClosedAt < b.ClosedAt ? 1 : -1))[0];
  const lists = useLists(store, ['staff']);
  const staff = lists.value?.staff ?? [];
  const me = staff.find((s) => s.UserId && s.UserId === ctx.user.id) ?? staff.find((s) => s.Name === ctx.user.name);
  const form = useForm({
    draft: 'hotel-open-shift', initial: { drawer: last?.Drawer ?? 'Front desk', cashier: '', count: {} },
    submit: async (v) => {
      const cash = countTotal(v.count);
      const done = await run(openShift, { drawer: v.drawer.trim(), cashier: v.cashier || me?.id, openingCash: cash.toFixed(2), openingCount: countGiven(v.count) }, { saved: said('The shift is open', `It starts with ${money(cash, { currency: true })} in the drawer.`) });
      ctx.update({ shift: done.result.id });
      return done;
    },
  });
  return html`<${Screen} title="Open a shift" sub=${showDate(ctx.businessDate)}>
    <${Form} form=${form} big submitLabel="Open the shift" hotkey="F9"><${Stack}>
      <p>Count the cash in the drawer before you take any money. Type how many pieces there are of each.</p>
      ${last && html`<${Notice} tone="info" title=${`Shift ${last.Number} closed with ${money(last.CountedCash, { currency: true })}`}>If cash was taken to the bank since then, count what is there now.<//>`}
      <${CashCount} ...${form.field('count')} />
      <${Columns} min=${220}>
        <${Select} label="Cashier" required options=${staff.map((s) => ({ value: s.id, label: s.Name }))} ...${form.field('cashier')} value=${form.values.cashier || me?.id || ''} />
        <${TextInput} label="Drawer" required ...${form.field('drawer')} />
      <//>
    <//><//>
    <${PastShifts} rows=${past} navigate=${navigate} />
  <//>`;
}

function OneShift({ store, ctx, run, navigate, id, past, current }) {
  const read = useLoad(() => shiftReport(store, { shift: id }, ctx), [store, id]);
  const [closing, setClosing] = useState(false);
  const [printing, setPrinting] = useState(false);
  const r = read.value;
  const s = r?.shift;
  const open = s?.state === 'Open';
  if (closing && open) return html`<${CloseShift} ...${{ ctx, run, report: r, onBack: () => setClosing(false), onClosed: () => { setClosing(false); navigate('hotel-shift', { id }); } }} />`;
  return html`<${Screen} title=${s ? `Shift ${s.Number ?? ''}` : 'Shift'} sub=${s && `${s.Drawer}. Opened ${showTime(s.OpenedAt)}. ${open ? 'Open now' : `Closed ${showTime(s.ClosedAt)}`}`}
    more=${s && html`${open ? html`<${Button} main icon="lock" hotkey="F9" onClick=${() => setClosing(true)}>Count and close the shift<//>` : !current && html`<${Button} main onClick=${() => navigate('hotel-shift')}>Open a new shift<//>`}<${Button} icon="print" onClick=${() => setPrinting(true)}>Print the shift report<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${!open && html`<${Notice} tone=${overShortWords(r.overShort) === 'Exact' ? 'good' : 'wait'} title=${overShortWords(r.overShort) === 'Exact' ? 'The cash was exact' : `The cash was ${overShortWords(r.overShort).toLowerCase()} by ${money(String(r.overShort).replace('-', ''), { currency: true })}`}>${s.CloseNote || 'This shift is closed and can no longer change.'}<//>`}
      <${Columns} min=${320}>
        <${Panel} title="Cash in the drawer"><${Sums} rows=${cashRows(r)} label="Cash" /><//>
        <${Panel} title="Money by means">${r.byMeans.length === 0 ? html`<p class="hint">No money was taken yet.</p>` : html`<${Sums} rows=${r.byMeans.map((m) => [`${meansName(m)} (${plural(m.count, 'entry', 'entries')})`, m.net])} label="Money by means" />`}<//>
      <//>
      <${Panel} title="Payments in this shift"><${DataTable} caption="Payments" columns=${paymentColumns} rows=${r.payments} onOpen=${(p) => p.Booking && navigate('hotel-bill', { id: p.Booking })} openLabel="Open the bill of payment" empty=${{ title: 'No payments yet' }} /><//>
    <//>`}<//>
    <${PastShifts} rows=${past.filter((x) => x.id !== id)} navigate=${navigate} />
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="shift-report" title="Shift report" sizes onClose=${() => setPrinting(false)}>${(size) => html`<${MoneySheet} report=${r} title=${showDate(s.BusinessDate)} small=${size === '80mm'} />`}<//>`}
  <//>`;
}
