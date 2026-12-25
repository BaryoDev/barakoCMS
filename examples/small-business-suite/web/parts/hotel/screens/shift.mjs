import { html, Screen, Panel, Stack, Row, Columns, Button, Facts, Loading, Notice, TextInput, Form, useForm, useEffect, useLoad, useState, dec, money, showDate, showTime } from '../../../shell/kit.mjs';
import { lateWords } from '../../shared/own-shift.mjs';
import { shiftName } from '../../shared/shift-name.mjs';
import { closeShift, openShift } from '../commands.mjs';
import { dayReport, inHouse, shiftReport } from '../reports.mjs';
import { ListTable } from './list-table.mjs';
import { CHARGE_KINDS, above, below, plural, said, useLists, useRows, isManager, named, numberColumn, NO_NUMBER } from './common.mjs';
import { NoShift, useShift } from './drawer.mjs';
import { CashCount, countGiven, countTotal } from './cash-count.mjs';
import { CloseShift } from '../../shared/shift-closing.mjs';
import { MoneySheet, cashRows, meansRows, paymentColumns, slipRows, slipWords, slipsAreOff } from './money-report.mjs';
import { ReportPrint as PrintSheet } from './report-kit.mjs';
import { Sums } from './sums.mjs';

const PAST = 400;

export function Shift({ store, ctx, run, navigate, params }) {
  const drawer = useShift(store, ctx);
  const { own, late, open, drawers, choose, loading } = drawer;
  const past = useRows(store, 'shift', { state: 'Closed', limit: PAST });
  const shown = params.id ?? own?.id;
  // The form must not change under somebody who is already counting, so it waits once for the staff and the earlier shifts.
  const others = drawers.filter((d) => d.id !== shown);
  const lists = useLists(store, ['staff']);
  const [ready, setReady] = useState(false);
  useEffect(() => { if (!loading && !past.loading && lists.value) setReady(true); }, [loading, past.loading, lists.value]);
  if (!shown && lists.error) return html`<${Screen} title=${shiftName(ctx, 'hotel')}><${Loading} of=${lists}>${() => null}<//><//>`;
  if (!shown && !ready) return html`<${Screen} title=${shiftName(ctx, 'hotel')}><p class="waiting" role="status">Getting the shift...</p><//>`;
  if (!shown && !drawer.holds) return html`<${Screen} title=${shiftName(ctx, 'hotel', 'Shifts')}><${NoShift} drawer=${drawer} /><${PastShifts} rows=${past.rows} navigate=${navigate} /><//>`;
  if (!shown) return html`<${OpenShift} ...${{ ctx, run, past: past.rows, open, others, late, choose, staff: lists.value.staff, navigate }} />`;
  return html`<${OneShift} key=${shown} ...${{ store, ctx, run, navigate, id: shown, past: past.rows, own, others, late }} />`;
}

function PastShifts({ rows, navigate }) {
  return html`<${Panel} title="Earlier shifts">${rows.length >= PAST - 1 && html`<p>The last ${PAST} shifts. For earlier ones open Reports, then Shifts, and choose the days.</p>`}<${ListTable} caption="Earlier shifts" file="shifts" rows=${rows} sort="-Number" pageSize=${20} onOpen=${(s) => navigate('hotel-shift', { id: s.id })}
    empty=${{ title: 'No closed shifts yet' }} columns=${[
      numberColumn('Shift'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'late', title: 'Entered late', value: lateWords }, { key: 'OpenedAt', title: 'Opened', type: 'datetime' }, { key: 'ClosedAt', title: 'Closed', type: 'datetime' },
      { key: 'CountedCash', title: 'Cash counted', type: 'money' }, { key: 'OverShort', title: 'Cash over or short', type: 'money' }, { key: 'slips', title: 'Slips', wrap: true, value: (s) => slipWords(s.Report ?? {}) }]} /><//>`;
}

/** Shifts for entries that came late are open beside the one of today, and are reached only from here. */
function LateShifts({ late, shown, navigate }) {
  return late.filter((s) => s.id !== shown).map((s) => html`<${Notice} key=${s.id} tone="wait" title=${`A shift for late entries of ${showDate(s.BusinessDate)} is open`} action=${html`<${Button} onClick=${() => navigate('hotel-shift', { id: s.id })}>Look at it<//>`}>New payments do not go into it. Close it when everything is entered.<//>`);
}

/** The drawers other people work from now, for an owner or supervisor who has to look or to close one. */
function OtherShifts({ others, navigate }) {
  return others.length > 0 && html`<${Panel} title="Other open shifts"><${Row}>${others.map((d) => html`<${Button} key=${d.id} onClick=${() => navigate('hotel-shift', { id: d.id })}>${d.name}<//>`)}<//><//>`;
}

function OpenShift({ ctx, run, past, open, others, late, choose, staff, navigate }) {
  const inUse = open.map((s) => s.Drawer);
  const last = [...past].sort((a, b) => (a.ClosedAt < b.ClosedAt ? 1 : -1)).find((s) => !inUse.includes(s.Drawer));
  const me = staff.find((s) => s.UserId && s.UserId === ctx.user.id);
  const form = useForm({
    draft: 'hotel-open-shift', initial: { drawer: last?.Drawer ?? (inUse.includes('Front desk') ? '' : 'Front desk'), count: {} },
    check: (v) => ({ drawer: inUse.includes(v.drawer.trim()) && 'Somebody else has a shift open with this drawer. Type the name of yours.' }),
    submit: async (v) => {
      const cash = countTotal(v.count);
      const done = await run(openShift, { drawer: v.drawer.trim(), cashier: me?.id, openingCash: cash.toFixed(2), openingCount: countGiven(v.count) }, { saved: said('The shift is open', `It starts with ${money(cash, { currency: true })} in the drawer.`) });
      choose(null);
      ctx.update({ shift: done.result.id });
      return done;
    },
  });
  const counted = countTotal(form.values.count);
  const before = [...past].sort((a, b) => (a.ClosedAt < b.ClosedAt ? 1 : -1)).find((x) => x.Drawer === form.values.drawer.trim());
  return html`<${Screen} title="Open a shift" sub=${showDate(ctx.businessDate)}>
    <${LateShifts} late=${late} navigate=${navigate} />
    ${!me && html`<${Notice} tone="wait" title="You cannot open a shift yet">Your sign-in is not linked to your name in the staff list. Ask the owner: Setup, Staff says how it is linked.<//>`}
    <${Form} form=${form} big submitLabel="Open the shift" hotkey="F9"><${Stack}>
      <p>Count the cash in the drawer before you take any money. Type how many pieces there are of each.</p>
      ${last && html`<${Notice} tone="info" title=${`${named('Shift', last.Number)} closed with ${money(last.CountedCash, { currency: true })}`}>If cash was taken to the bank since then, count what is there now.<//>`}
      <${CashCount} ...${form.field('count')} />
      ${before && !counted.isZero() && !counted.eq(dec(before.CountedCash)) && html`<${Notice} tone="wait" title=${`${money(counted.sub(dec(before.CountedCash)).abs(), { currency: true })} ${above(counted.sub(dec(before.CountedCash))) ? 'more' : 'less'} than when this drawer was closed`}>Find out why before you open, or carry on if the cash was moved on purpose.<//>`}
      <${Columns} min=${220}>
        <${Facts} items=${[['Cashier', me?.Name ?? ctx.user.name]]} />
        <${TextInput} label="Drawer" required ...${form.field('drawer')} />
      <//>
    <//><//>
    <${OtherShifts} others=${others} navigate=${navigate} />
    <${PastShifts} rows=${past} navigate=${navigate} />
  <//>`;
}

/** The shift with the sales of its day, and what is worth a look before the drawer is closed. */
async function readShift(store, id, ctx) {
  const report = await shiftReport(store, { shift: id }, ctx);
  const date = report.shift.BusinessDate;
  const [day, inside] = await Promise.all([dayReport(store, { date }, ctx), report.shift.state === 'Open' ? inHouse(store, { date }, ctx) : { rows: [] }]);
  return { ...report, vat: day.vat, saysVat: day.saysVat, chargesByKind: day.chargesByKind, stillHere: inside.rows.filter((g) => g.overdue && dec(g.balance).isZero()), overpaid: inside.rows.filter((g) => below(g.balance)) };
}

function Reminders({ r, navigate }) {
  const say = (guests, title, words) => guests.length > 0 && html`<${Notice} tone="info" title=${title}>${words} <${Stack} tight>${guests.map((g) => html`<div key=${g.id}><${Button} onClick=${() => navigate('hotel-bill', { id: g.id })}>Open the bill of ${g.GuestName}, room ${g.rooms.join(', ')}<//></div>`)}<//><//>`;
  return html`${say(r.stillHere, `${plural(r.stillHere.length, 'guest')} paid in full but not checked out`, 'Their stay is over. Check them out if they have left.')}
    ${say(r.overpaid, `${plural(r.overpaid.length, 'bill')} with money to give back`, 'More was paid than was charged.')}`;
}

function Sales({ r }) {
  return html`<${Panel} title=${`Sales of ${showDate(r.shift.BusinessDate, 'short')}`}><p class="hint">Every charge dated that day, by all shifts, paid or not.</p>
    <${Sums} label="Sales of the day" rows=${[...r.chargesByKind.map((k) => [`${CHARGE_KINDS[k.kind] ?? k.kind} (${k.count})`, k.total]), ['Total charges', r.vat.total, 'total'], r.saysVat && ['VAT in it', r.vat.vat, 'note'], ['Senior and PWD discount given', r.vat.statutoryDiscount, 'note']]} /><//>`;
}

function OneShift({ store, ctx, run, navigate, id, past, own, others, late }) {
  const read = useLoad(() => readShift(store, id, ctx), [store, id]);
  const [closing, setClosing] = useState(false);
  const [printing, setPrinting] = useState(false);
  const r = read.value;
  const s = r?.shift;
  const open = s?.state === 'Open';
  const mayClose = open && (s.id === own?.id || late.some((one) => one.id === s.id) || isManager(ctx));
  if (closing && mayClose) return html`<${CloseShift} ...${{ store, run, close: closeShift, report: r, draft: 'hotel-close-shift', onBack: () => setClosing(false), onClosed: () => { ctx.update({ shift: null, businessDate: null }); setClosing(false); navigate('hotel-shift', { id }); } }} />`;
  return html`<${Screen} title=${s ? named('Shift', s.Number) : shiftName(ctx, 'hotel')} sub=${s && `${s.Drawer}. Opened ${showTime(s.OpenedAt)}. ${open ? 'Open now' : `Closed ${showTime(s.ClosedAt)}`}`}
    more=${s && html`${mayClose ? html`<${Button} main icon="lock" hotkey="F9" onClick=${() => setClosing(true)}>Count and close the shift<//>` : !own && html`<${Button} main onClick=${() => navigate('hotel-shift')}>Open a new shift<//>`}<${Button} icon="print" onClick=${() => setPrinting(true)}>Print the shift report<//>`}>
    <${LateShifts} late=${late} shown=${id} navigate=${navigate} />
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${lateWords(s) && html`<${Notice} tone="wait" title="This shift was entered late">${lateWords(s)}.<//>`}
      ${!open && html`<${Notice} tone=${r.differenceWords || slipsAreOff(r) ? 'wait' : 'good'} title=${r.differenceWords.replace(/\.$/, '') || 'The cash was exact'}>${s.CloseNote || 'This shift is closed and can no longer change.'}<//>`}
      ${open && html`<${Reminders} r=${r} navigate=${navigate} />`}
      <${Columns} min=${320}>
        <${Panel} title="Cash in the drawer"><${Sums} rows=${[...cashRows(r), ...slipRows(r)]} label="Cash and slips" /><//>
        <${Panel} title="Money by means">${r.byMeans.length === 0 ? html`<p class="hint">No money was taken yet.</p>` : html`<${Sums} rows=${meansRows(r, (m) => `(${plural(m.count, 'entry', 'entries')})`)} label="Money by means" />`}<//>
        <${Sales} r=${r} />
      <//>
      <${Panel} title="Payments in this shift"><${ListTable} caption="Payments" file=${`shift-${s.Number ?? 'new'}-payments`} columns=${paymentColumns} rows=${r.payments} onOpen=${(p) => p.Booking && navigate('hotel-bill', { id: p.Booking })} openLabel="Open the bill of payment" empty=${{ title: 'No payments yet' }} /><//>
    <//>`}<//>
    <${OtherShifts} others=${others} navigate=${navigate} />
    <${PastShifts} rows=${past.filter((x) => x.id !== id)} navigate=${navigate} />
    ${printing && html`<${PrintSheet} store=${store} ctx=${ctx} name="shift-report" title="Shift report" number=${s.Number || NO_NUMBER} copyOf=${{ id: s.id, stamp: [s.state, r.byMeans, r.vat, r.overShort] }} sizes onClose=${() => setPrinting(false)}>${(size) => html`<${MoneySheet} report=${r} title=${showDate(s.BusinessDate)} small=${size === '80mm'} charges=${`Charges dated ${showDate(s.BusinessDate, 'short')}, all shifts`} />`}<//>`}
  <//>`;
}
