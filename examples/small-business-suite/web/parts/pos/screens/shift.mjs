import { html, Button, Columns, DataTable, Dialog, Facts, Form, KeyFigure, KeyFigures, Loading, MoneyInput, Notice, OtherDevices, Panel, Screen, SheetRows, Stack, TextInput, dec, money, qty, showDate, showTime, useForm, useList, useLoad, useState } from '../../../shell/kit.mjs';
import { openShift } from '../commands.mjs';
import { CashCount, countGiven, countTotal } from '../../hotel/screens/cash-count.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { Signatures } from '../../hotel/screens/signatures.mjs';
import { NO_NUMBER, ShiftNotice, above, flat, named, plural, said, seesShop, theOne, useTill, useWaiting } from './common.mjs';
import { lateWords } from '../../shared/own-shift.mjs';
import { shiftName } from '../../shared/shift-name.mjs';
import { isManager } from './approve.mjs';
import { closeNoted } from './noted.mjs';
import { cashRows, meansRows, overShortWords, paymentColumns, readShift, salesRows } from './shift-data.mjs';

export function Shift({ store, ctx, run, navigate, params }) {
  const till = useTill(store, ctx);
  const closed = useList(store, 'shift', { state: 'Closed' });
  const past = closed.rows.map(flat);
  const listed = past.filter((s) => seesShop(ctx.user) || s.Cashier === till.me?.id);
  const shown = params.id ?? till.shift?.id;
  if (till.loading || closed.loading) return html`<${Screen} title=${shiftName(ctx, 'pos')}><p class="waiting" role="status">Getting the shift...</p><//>`;
  if (!shown && !till.holds) return html`<${Screen} title=${shiftName(ctx, 'pos', 'Shifts')}><${ShiftNotice} ...${{ till, ctx, navigate }} /><${PastShifts} rows=${listed} staff=${till.staff} navigate=${navigate} /><//>`;
  if (!shown) return html`<${OpenShift} ...${{ store, ctx, run, till, past, listed, navigate }} />`;
  return html`<${OneShift} key=${shown} ...${{ store, ctx, run, navigate, till, listed, id: shown }} />`;
}

function PastShifts({ rows, staff, navigate }) {
  return html`<${Panel} title="Earlier shifts"><${ListTable} caption="Earlier shifts" file="shifts" rows=${rows} sort="-ClosedAt" pageSize=${10} onOpen=${(s) => navigate('pos-shift', { id: s.id })} empty=${{ title: 'No closed shifts yet' }} columns=${[
    { key: 'Number', title: 'Shift', value: (s) => s.Number ?? NO_NUMBER }, { key: 'cashier', title: 'Cashier', value: (s) => staff.find((p) => p.id === s.Cashier)?.Name ?? '' }, { key: 'Drawer', title: 'Drawer' }, { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'late', title: 'Entered late', value: lateWords }, { key: 'ClosedAt', title: 'Closed', type: 'datetime' },
    { key: 'CountedCash', title: 'Cash counted', type: 'money' }, { key: 'OverShort', title: 'Over or short', type: 'money', total: true }]} /><//>`;
}

/** Shifts for entries that came late are open beside the one of today, and are reached only from here. */
function LateShifts({ till, shown, navigate }) {
  return till.late.filter((s) => s.id !== shown).map((s) => html`<${Notice} key=${s.id} tone="wait" title=${`A shift for late entries of ${showDate(s.BusinessDate)} is open`} action=${html`<${Button} onClick=${() => navigate('pos-shift', { id: s.id })}>Look at it<//>`}>New sales do not go into it. Close it when everything is entered.<//>`);
}

const lastOf = (past, drawer) => past.filter((s) => s.Drawer === drawer).sort((a, b) => (a.ClosedAt < b.ClosedAt ? 1 : -1))[0];

function OpenShift({ ctx, run, till, past, listed, navigate }) {
  const taken = till.open.map((s) => s.Drawer);
  const latest = [...past].sort((a, b) => (a.ClosedAt < b.ClosedAt ? 1 : -1)).find((s) => !taken.includes(s.Drawer));
  const form = useForm({
    draft: 'pos-open-shift', initial: { drawer: latest?.Drawer ?? (taken.includes('Store') ? '' : 'Store'), count: {} },
    check: (v) => ({ drawer: taken.includes(v.drawer.trim()) && 'Somebody else has a shift open with this drawer. Type the name of yours.' }),
    submit: async (v) => {
      const cash = countTotal(v.count);
      const done = await run(openShift, { drawer: v.drawer.trim(), cashier: till.me?.id, openingCash: cash.toFixed(2), openingCount: countGiven(v.count) }, { saved: said('The shift is open', `It starts with ${money(cash, { currency: true })} in the drawer.`) });
      ctx.update({ shift: done.result.id, businessDate: done.result.businessDate });
      if (ctx.tenant?.parts?.includes('pos') ?? true) navigate('pos-sell');
      return done;
    },
  });
  const counted = countTotal(form.values.count);
  const before = lastOf(past, form.values.drawer.trim());
  const diff = before && counted.sub(dec(before.CountedCash ?? 0));
  return html`<${Screen} title="Open a shift" sub=${showDate(ctx.businessDate)}>
    <${LateShifts} ...${{ till, navigate }} />
    ${till.drawers.length > 0 && html`<${ShiftNotice} ...${{ till, ctx, navigate }} what="Open your own shift below." />`}
    ${!till.me && html`<${Notice} tone="wait" title="You cannot open a shift yet">Your sign-in is not linked to your name in the staff list. Ask the owner: Setup, Staff says how it is linked.<//>`}
    <${Form} form=${form} big submitLabel="Open the shift"><${Stack}>
      <p>Count the cash in the drawer before the first sale. Type how many pieces there are of each.</p>
      <${Columns} min=${220}><${Facts} items=${[['Cashier', till.me?.Name ?? ctx.user.name]]} /><${TextInput} label="Drawer" required ...${form.field('drawer')} /><//>
      <${CashCount} ...${form.field('count')} />
      ${before && html`<${Notice} tone=${counted.isZero() || diff.isZero() ? 'info' : 'wait'} title=${counted.isZero() ? `This drawer closed with ${money(before.CountedCash, { currency: true })}` : diff.isZero() ? 'The same as when this drawer was closed' : `${money(diff.abs(), { currency: true })} ${above(diff) ? 'more' : 'less'} than when this drawer was closed`}>
        ${counted.isZero() || diff.isZero() ? `${named('Shift', before.Number)}. Closed ${showTime(before.ClosedAt)}.` : 'Find out why before you open, or carry on if cash was moved on purpose.'}<//>`}
    <//><//>
    <${PastShifts} rows=${listed} staff=${till.staff} navigate=${navigate} />
  <//>`;
}

function OneShift({ store, ctx, run, navigate, till, listed, id }) {
  const read = useLoad(() => readShift(store, id), [store, id]);
  const [closing, setClosing] = useState(false);
  const [printing, setPrinting] = useState('');
  const [earlier, setEarlier] = useState(false);
  const r = read.value;
  const s = r?.shift;
  const open = s?.state === 'Open';
  const mayClose = open && (isManager(ctx) || s.Cashier === till.me?.id);
  if (closing && open) return html`<${CloseShift} ...${{ store, ctx, run, till, report: r, onBack: () => setClosing(false), onClosed: () => { setClosing(false); if (ctx.shift === id) ctx.update({ shift: null, businessDate: null }); navigate('pos-shift', { id }); } }} />`;
  return html`<${Screen} title=${s ? named('Shift', s.Number) : shiftName(ctx, 'pos')} sub=${s && `${r.cashier}, ${s.Drawer}. Opened ${showTime(s.OpenedAt)}. ${open ? 'Open now' : `Closed ${showTime(s.ClosedAt)}${r.closedBy && ` by ${r.closedBy}`}`}`}
    more=${s && html`<${Button} icon="print" onClick=${() => setPrinting('report')}>Print the shift report<//><${Button} onClick=${() => setEarlier(true)}>Earlier shifts<//>`}
    main=${s && (mayClose ? html`<${Button} main icon="lock" onClick=${() => setClosing(true)}>Count and close the shift<//>` : !open && !till.shift && till.holds && html`<${Button} main onClick=${() => navigate('pos-shift')}>Open a new shift<//>`)}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      <${LateShifts} ...${{ till, shown: id, navigate }} />
      ${lateWords(s) && html`<${Notice} tone="wait" title="This shift was entered late">${lateWords(s)}.<//>`}
      ${!open && html`<${Notice} tone=${overShortWords(r.overShort) === 'Exact' ? 'good' : 'wait'} title=${overShortWords(r.overShort) === 'Exact' ? 'The cash was exact' : `${overShortWords(r.overShort)} by ${money(dec(r.overShort).abs(), { currency: true })}`}>${s.CloseNote || 'This shift is closed and can no longer change.'}<//>`}
      <${KeyFigures} label="This shift"><${KeyFigure} label="Sales" type="money" value=${r.vat.total} note=${plural(r.sales.count, 'sale')} /><${KeyFigure} label="Cash that should be there" type="money" value=${r.expectedCash} />
        <${KeyFigure} label="Voided" value=${r.sales.voided} /><${KeyFigure} label="Returns" value=${r.sales.returns} /><//>
      <${Columns} min=${300}>
        <${Panel} title="Cash in the drawer"><${Sums} label="Cash" rows=${cashRows(r)} /><//>
        <${Panel} title="Received by each way to pay">${r.byMeans.length === 0 ? html`<p class="hint">No money was taken yet.</p>` : html`<${Sums} label="Received by each way to pay" rows=${meansRows(r)} />`}<//>
        <${Panel} title="Sales of this shift"><${Sums} label="Sales of this shift" rows=${salesRows(r)} /><//>
      <//>
      <${Listed} title="Taken out of the drawer" rows=${r.takenOut} />
      <${Listed} title="Also put into the drawer" rows=${r.putIn} />
      <${Panel} title="Payments in this shift"><${ListTable} caption="Payments" file=${`shift-${s.Number ?? s.BusinessDate}-payments`} columns=${paymentColumns(r)} rows=${r.payments} tools=${html`<${Button} icon="print" onClick=${() => setPrinting('payments')}>Print this list<//>`} sort="-PaidAt" pageSize=${10} onOpen=${(p) => p.Sale && navigate('pos-sale', { id: p.Sale })} openLabel="Open the sale of payment" empty=${{ title: 'No payments yet' }} /><//>
    <//>`}<//>
    ${earlier && html`<${Dialog} open title="Earlier shifts" size="large" onClose=${() => setEarlier(false)}><${PastShifts} rows=${listed.filter((x) => x.id !== id)} staff=${till.staff} navigate=${navigate} /><//>`}
    ${printing === 'report' && html`<${ReportPrint} store=${store} ctx=${ctx} name="shift-report" title="Shift report" number=${s.Number ?? NO_NUMBER} sizes onClose=${() => setPrinting('')}>${() => html`<${ShiftSheet} r=${r} />`}<//>`}
    ${printing === 'payments' && html`<${ReportPrint} store=${store} ctx=${ctx} name="shift-payments" title="Payments of the shift" number=${s.Number ?? NO_NUMBER} onClose=${() => setPrinting('')}>${() => html`<${PaymentSheet} r=${r} />`}<//>`}
  <//>`;
}

function Listed({ title, rows }) {
  if (rows.length === 0) return null;
  return html`<${Panel} title=${title}><${DataTable} caption=${title} rows=${rows} columns=${[{ key: 'number', title: 'Number' }, { key: 'what', title: 'What' }, { key: 'note', title: 'For' }, { key: 'amount', title: 'Amount', type: 'money', total: true }]} /><//>`;
}

const OTHERS = [['card', 'Card slips', ['Card']], ['cheque', 'Cheques', ['Cheque']], ['other', 'E-wallet and bank transfers', ['EWallet', 'BankTransfer']]];

function CloseShift({ store, ctx, run, till, report: r, onBack, onClosed }) {
  const { shift, expected } = r;
  const items = useWaiting(store).items.filter((item) => item.status !== 'other');
  const asked = OTHERS.filter(([, , kinds]) => r.byMeans.some((m) => kinds.includes(m.means)));
  const form = useForm({
    draft: `pos-close-shift-${shift.id}`, initial: { count: {}, card: '', cheque: '', other: '', note: '' },
    check: (v) => ({
      count: Object.keys(countGiven(v.count)).length === 0 && above(expected.cash) && 'Count the cash first.',
      note: differences(v).length > 0 && !v.note.trim() && 'Write a short note about the difference, or count again.',
    }),
    submit: async (v) => {
      const cash = countTotal(v.count);
      const off = differences(v);
      const words = off.map(([label, diff]) => `${label}: ${overShortWords(diff).toLowerCase()} by ${money(diff.abs(), { currency: true })}`).join('. ');
      await run(closeNoted, {
        shift: shift.id, counted: { cash: cash.toFixed(2), ...Object.fromEntries(asked.map(([key]) => [key, v[key]])) }, count: countGiven(v.count), note: v.note.trim(), by: till.me?.id,
        log: off.length > 0 && { action: 'Shift closed with a difference', subject: named('Shift', shift.Number), id: shift.id, detail: words, reason: v.note.trim() },
      }, { saved: said(`${shift.Number ? `Shift ${shift.Number}` : 'The new shift'} is closed`, words ? `${words}.` : 'Everything was exact.') });
      onClosed();
    },
  });
  const differences = (v) => [['Cash', countTotal(v.count).sub(dec(expected.cash))], ...asked.map(([key, label]) => [label, dec(v[key] || 0).sub(dec(expected[key]))])].filter(([, diff]) => !diff.isZero());
  const v = form.values;
  const cash = countTotal(v.count);
  const diff = cash.sub(dec(expected.cash));
  const words = overShortWords(diff);
  return html`<${Screen} title=${`Close ${theOne('shift', shift.Number)}`} sub="Count the drawer, then compare.">
    ${items.length > 0 && html`<${Notice} tone="wait" title=${`${plural(items.length, 'entry', 'entries')} not sent yet`}>They are counted here already. Leave this device on until they are sent.<//>`}
    <${Form} form=${form} big submitLabel="Close the shift" onCancel=${onBack} cancelLabel="Not yet"><${Stack}>
      <${OtherDevices} store=${store} />
      <${Panel} title="1. Count the cash"><${CashCount} ...${form.field('count')} />${form.errors.count && html`<p class="error">${form.errors.count}</p>`}<//>
      ${asked.length > 0 && html`<${Panel} title="2. Add up the slips"><${Columns} min=${200}>${asked.map(([key, label]) => html`<${MoneyInput} key=${key} label=${label} required min="0" hint=${`The sales say ${money(expected[key])}.`} ...${form.field(key)} />`)}<//><//>`}
      <${Panel} title=${`${asked.length > 0 ? 3 : 2}. Compare`}>
        <${Sums} label="Compare" rows=${[['Cash that should be there', expected.cash], ['Cash counted', cash], [words === 'Exact' ? 'Difference' : words, diff, 'total']]} />
        ${!diff.isZero() && !cash.isZero() && html`<${Notice} tone="wait" title=${`${words} by ${money(diff.abs(), { currency: true })}`}>Count once more. If it stays the same, write a note and close.<//>`}
        <${TextInput} label="Note" multiline ...${form.field('note')} required=${false} hint="Needed when something is over or short." />
      <//>
    <//><//>
  <//>`;
}

const pieces = (count) => Object.entries(count ?? {}).sort((a, b) => dec(b[0]).cmp(dec(a[0]))).map(([piece, many]) => [`${qty(many)} x ${money(piece)}`, money(dec(piece).mul(dec(many))), 'note']);
const asText = (rows) => rows.map(([label, amount, look]) => [label, money(amount), look === 'total' ? 'strong' : look]);

const PaymentSheet = ({ r }) => html`<${Stack} tight><${SheetRows} rows=${[['Cashier', r.cashier], ['Drawer', r.shift.Drawer], ['Day', showDate(r.shift.BusinessDate)]]} /><${PaperTable} columns=${paymentColumns(r)} rows=${r.payments} /><//>`;

function ShiftSheet({ r }) {
  const { shift: s } = r;
  const opening = pieces(r.opening.count);
  const closing = pieces(s.ClosingCount);
  const others = r.differences ? [['Card', 'card'], ['Cheque', 'cheque'], ['E-wallet and bank', 'other']].filter(([, key]) => r.counted[key] !== null).flatMap(([label, key]) => [[`${label} counted`, money(r.counted[key])], [`${label}, ${overShortWords(r.differences[key]).toLowerCase()}`, money(r.differences[key])]]) : [];
  return html`<${Stack} tight>
    <${SheetRows} rows=${[[`Cashier: ${r.cashier}`], [`Drawer: ${s.Drawer}`], lateWords(s) && [lateWords(s)], [`Opened ${showTime(s.OpenedAt)}`], [s.ClosedAt ? `Closed ${showTime(s.ClosedAt)}${r.closedBy && ` by ${r.closedBy}`}` : 'Still open']].filter(Boolean)} />
    <${SheetRows} rows=${asText(cashRows(r))} />
    ${opening.length > 0 && html`<${SheetRows} rows=${[['Counted at opening', undefined, 'strong'], ...opening]} />`}
    ${closing.length > 0 && html`<${SheetRows} rows=${[['Counted at closing', undefined, 'strong'], ...closing]} />`}
    <${SheetRows} rows=${[['By each way to pay', undefined, 'strong'], ...asText(meansRows(r)), ...others]} />
    <${SheetRows} rows=${[[`Sales (${r.sales.count})`, undefined, 'strong'], ...asText(salesRows(r)), ['Voided sales', String(r.sales.voided)], ['Returns', String(r.sales.returns)]]} />
    ${[['Taken out of the drawer', r.takenOut], ['Also put into the drawer', r.putIn]].filter(([, rows]) => rows.length > 0)
    .map(([title, rows]) => html`<${SheetRows} key=${title} rows=${[[title, undefined, 'strong'], ...rows.map((t) => [[t.what, t.number, t.note].filter(Boolean).join(', '), money(t.amount)])]} />`)}
    ${s.CloseNote && html`<p>Note: ${s.CloseNote}</p>`}
    <${Signatures} names=${['Cashier', 'Checked by']} />
  <//>`;
}
