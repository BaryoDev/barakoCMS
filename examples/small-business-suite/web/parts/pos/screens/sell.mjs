// The selling screen. The box for scanning is always ready: whatever is typed anywhere on the screen ends up in it.
import { html, useEffect, useMemo, useRef, useState, Button, Empty, Loading, Notice, Screen, SearchPicker, Stack, dec, money, qty, showTime, useHotkeys, useLoad } from '../../../shell/kit.mjs';
import { drafts } from '../../../shell/session.mjs';
import { CommandError } from '../../hotel/commands/common.mjs';
import { quote } from '../commands.mjs';
import { heldTickets } from '../../shared/open-sales.mjs';
import { justNote, dropNoted, sellNoted } from './noted.mjs';
import { addLine, currentLine, EMPTY, findItems, fromHeld, isChanged, isNearlyFull, isNewSale, loweredLog, stepLine, takeOffLine, toInput } from './ticket.mjs';
import { describe, quick, useCatalog } from './catalog.mjs';
import { ShiftNotice, itemsIn, plural, useTill, useWaiting } from './common.mjs';
import { useAsking, useReason, withApproval } from './approve.mjs';
import { LastSale, Lines, TotalPanel, useAccount } from './sell-parts.mjs';
import { LineDialog } from './sell-line.mjs';
import { DeliveryDialog } from './sell-delivery.mjs';
import { DeliveryPrint } from './delivery-papers.mjs';
import { DiscountDialog } from './sell-discount.mjs';
import { LayawayDialog } from './layaway-start.mjs';
import { CustomerDialog } from './sell-customer.mjs';
import { HeldDialog, HoldDialog } from './sell-hold.mjs';
import { PayDialog } from './sell-pay.mjs';
import { SlipPrint } from './slip.mjs';

const DRAFT = 'pos-sell';
const isTouch = () => globalThis.matchMedia?.('(pointer: coarse)').matches ?? false;

function useTicket() {
  const [ticket, setTicket] = useState(() => ({ ...EMPTY, ...drafts.load(DRAFT)?.values }));
  const [keptFrom, setKeptFrom] = useState(() => (drafts.load(DRAFT)?.values.lines.length ? drafts.load(DRAFT).at : null));
  const latest = useRef(ticket);
  const put = (next) => {
    latest.current = next;
    setTicket(next);
    if (next.lines.length || next.customer || next.ticket) drafts.save(DRAFT, next); else drafts.clear(DRAFT);
  };
  const change = (patch) => put({ ...latest.current, ...(typeof patch === 'function' ? patch(latest.current) : patch) });
  return { ticket, change, latest, keptFrom, clear: (next = {}) => { setKeptFrom(null); put({ ...EMPTY, ...next }); } };
}

/** The sums of the sale. `ready` is false for the moment in which they belong to the sale as it was before the last key. */
function useQuote(store, catalog, ticket, ctx) {
  const [state, setState] = useState({ key: '', value: null, error: null });
  const input = toInput(ticket);
  const key = `${JSON.stringify(input)}|${ctx.businessDate}`;
  useEffect(() => {
    if (!catalog || ticket.lines.length === 0) { setState({ key, value: null, error: null }); return undefined; }
    let on = true;
    quote(quick(store), input, ctx).then((value) => on && setState({ key, value, error: null }), (error) => on && setState({ key, value: null, error }));
    return () => { on = false; };
  }, [key, catalog]);
  return { ...state, ready: state.key === key };
}

function useNarrow() {
  const [narrow, setNarrow] = useState(() => matchMedia('(max-width: 699px)').matches);
  useEffect(() => {
    const query = matchMedia('(max-width: 699px)');
    const tell = () => setNarrow(query.matches);
    query.addEventListener('change', tell);
    return () => query.removeEventListener('change', tell);
  }, []);
  return narrow;
}

/** A scanner types without looking where the cursor is, so its first digit brings the cursor back to the box. */
function useAlwaysReady(box) {
  useEffect(() => {
    if (!isTouch()) box.current?.focus();
    const back = (event) => {
      if (event.key.length !== 1 || event.key === ' ' || event.ctrlKey || event.metaKey || event.altKey) return;
      if (document.querySelector('dialog[open]') || event.target.matches?.('input, select, textarea')) return;
      box.current?.focus();
    };
    document.addEventListener('keydown', back, true);
    return () => document.removeEventListener('keydown', back, true);
  }, []);
}

/**
 * A whole code is taken the moment Enter comes, before the list has answered. Otherwise a fast scanner's next digits would land behind
 * the ones still in the box, and two items would become one unknown code.
 */
function useFastScan(box, options, onPick) {
  const now = useRef(null);
  now.current = { options, onPick };
  useEffect(() => {
    const take = (event) => {
      const input = box.current;
      if (event.key !== 'Enter' || event.target !== input || input.value.trim() === '') return;
      const typed = input.value;
      const [hit, ...others] = findItems(now.current.options, typed);
      if (!hit || others.length > 0 || hit.disabled || hit.code !== typed) return;
      event.preventDefault();
      event.stopPropagation();
      input.value = '';
      // The box forgets its text and shuts its list when it is left.
      input.dispatchEvent(new FocusEvent('blur'));
      now.current.onPick(hit);
    };
    document.addEventListener('keydown', take, true);
    return () => document.removeEventListener('keydown', take, true);
  }, []);
}

function WaitingNotice({ store }) {
  const { online, slow, items } = useWaiting(store);
  const sales = items.filter((item) => item.status !== 'conflict' && item.steps.some((step) => step.transition === 'Complete')).length;
  const refused = items.filter((item) => item.status === 'conflict').length;
  if (refused > 0) return html`<${Notice} tone="bad" title=${`${plural(refused, 'entry', 'entries')} not accepted by the server`}>Press the red status in the menu to see why. Nothing is lost while it is listed there.<//>`;
  if (slow) return html`<${Notice} tone="wait" title="The server is slow. You can keep selling">${sales > 0 ? `${plural(sales, 'sale')} kept on this device, not saved by the server yet. ` : ''}This device keeps trying by itself. Do not enter a sale a second time.<//>`;
  if (online) return null;
  return html`<${Notice} tone="wait" title="No internet. You can keep selling">${sales > 0 ? `${plural(sales, 'sale')} kept on this device, not sent yet. ` : 'Sales are kept on this device. '}They are sent by themselves when the internet is back, and get their numbers then.<//>`;
}

/** What ends or shortens a sale. Each is saved with a line in Reports, Activity. */
function useSaving({ store, run, me, newId, ticket, latest, change, clear, sums, account, goods, ask, setLast, close }) {
  const finish = async (payments, more = {}) => {
    if (!sums.ready || !sums.value) throw new CommandError('The total is still being worked out. Try once more.');
    const sold = latest.current;
    const done = await run(withApproval(sellNoted, more.as ?? null), {
      ...toInput(sold, me), ticket: sold.ticket || undefined, asNew: isNewSale(sold), payments, by: me, dueDate: more.dueDate, approvedBy: more.approvedBy, log: [...logOf(sold, sums.value.totals), ...loweredLog(sold), ...(more.log ?? [])],
    });
    const entry = await store.get(done.result.id).catch(() => null);
    setLast({ ...done.result, number: entry?.data.Number, queued: done.queued, customer: account.name, delivery: Boolean(sold.delivery) });
    clear();
    goods.afterSale(sold.lines.map((l) => l.item));
    close();
  };
  const totalText = () => money(sums.value?.totals.total ?? 0, { currency: true });
  const cancel = () => ask({
    title: 'Cancel this sale?', submitLabel: 'Cancel the sale', body: `${plural(ticket.lines.length, 'line')} for ${totalText()}. Nothing was paid yet.`,
    onYes: async ({ reason, approvedBy, as }) => {
      const log = [{ action: 'Sale cancelled before payment', subject: ticket.label ? `Held sale ${ticket.label}` : 'Sale', reason, approvedBy, detail: `${linesText(ticket)}. ${totalText()}` }, ...loweredLog(ticket)];
      if (ticket.ticket) await run(withApproval(dropNoted, as), { ticket: ticket.ticket, reason, by: me, log });
      else await run(withApproval(justNote, as), { by: me, log }, { saved: { title: 'Sale cancelled', detail: 'Nothing was sold. The reason is kept in Reports, Activity.' } });
      clear();
    },
  });
  const takeOff = (key) => ask({
    title: 'Take this line off?', submitLabel: 'Take it off', body: linesText({ lines: ticket.lines.filter((l) => l.key === key) }),
    onYes: async ({ reason, approvedBy, as }) => {
      const [gone] = latest.current.lines.filter((l) => l.key === key);
      const id = ticket.ticket || latest.current.sale || newId();
      const amount = money(dec(gone.qty).mul(dec(gone.price ?? gone.first)).round(2), { currency: true });
      const log = [{ action: 'Line taken off a sale', subject: gone.name, reason, approvedBy, detail: `${linesText({ lines: [gone] })}. ${amount}` }, ...loweredLog({ lines: [gone] })];
      await run(withApproval(justNote, as), { by: me, log: log.map((one) => ({ ...one, id })) });
      change((now) => takeOffLine(now, key, id));
    },
  });
  return { finish, cancel, takeOff };
}

export function Sell({ store, ctx, run, navigate }) {
  const till = useTill(store, ctx);
  const goods = useCatalog(store);
  return html`<${Loading} of=${{ value: goods.catalog, loading: goods.catalog === null, error: goods.catalog ? null : goods.error, reload: goods.reload }}>
    ${() => goods.catalog && html`<${Till} ...${{ store, ctx, run, navigate, till, goods }} />`}<//>`;
}

/** What a scan or a pressed item does: a new line, or the reason why not. */
function picking({ ctx, catalog, latest, change, setLast, setProblem }) {
  return (option) => {
    setProblem('');
    if (option.missing) return setProblem(`No item has the code or name "${option.missing}". Look at the code, or type part of the name.`);
    if (option.price === undefined || option.price === null) return setProblem(`${option.title} has no price yet. A supervisor can set it in Setup, Items.`);
    if (isNearlyFull(latest.current, (item) => catalog.items.get(item)?.TrackStock) && !latest.current.lines.some((l) => l.item === option.item)) {
      return setProblem('This sale is as long as one sale can be. Take the payment, then start a second sale for the rest.');
    }
    setLast(null);
    return change((now) => addLine(now, option, ctx.id()));
  };
}

function OpenDialog({ open, setOpen, dialog, line, waiting, canPay, finish, takeOff, onHeld, onTake, onLayaway }) {
  const onCustomer = () => setOpen('customer');
  return html`
    ${open === 'line' && line && html`<${LineDialog} ...${dialog} line=${line} onTakeOff=${() => { dialog.onClose(); takeOff(line.key); }} />`}
    ${open === 'discount' && html`<${DiscountDialog} ...${dialog} />`}
    ${open === 'delivery' && html`<${DeliveryDialog} ...${dialog} onCustomer=${onCustomer} />`}
    ${open === 'layaway' && canPay && html`<${LayawayDialog} ...${dialog} onCustomer=${onCustomer} onSaved=${onLayaway} />`}
    ${open === 'customer' && html`<${CustomerDialog} ...${dialog} />`}
    ${open === 'hold' && html`<${HoldDialog} ...${dialog} onHeld=${onHeld} />`}
    ${open === 'held' && html`<${HeldDialog} ...${dialog} rows=${waiting} onTake=${onTake} />`}
    ${open === 'pay' && canPay && html`<${PayDialog} ...${dialog} onFinish=${finish} onCustomer=${onCustomer} />`}`;
}

function Till({ store, ctx, run, navigate, till, goods }) {
  const { catalog, onHand } = goods;
  const { ticket, change, latest, keptFrom, clear } = useTicket();
  const sums = useQuote(store, catalog, ticket, ctx);
  const box = useRef(null);
  const [open, setOpen] = useState('');
  const [last, setLast] = useState(null);
  const [problem, setProblem] = useState('');
  const [printing, setPrinting] = useState(null);
  const held = useLoad(() => heldTickets(store), [store]);
  const account = useAccount(store, ticket.customer);
  const [askBox, ask] = useAsking({ store, ctx, staff: till.staff });
  const narrow = useNarrow();
  useAlwaysReady(box);
  const options = useMemo(() => catalog.options.map((o) => ({ ...o, sub: describe(o, onHand) })), [catalog, goods.levels]);
  const find = useMemo(() => async (text) => findItems(options, text), [options]);
  const factors = useMemo(() => new Map(catalog.options.map((o) => [o.id, o.factor])), [catalog]);
  const line = currentLine(ticket);
  const any = ticket.lines.length > 0;
  const waiting = (held.value ?? []).filter((sale) => sale.id !== ticket.ticket);
  const close = () => setOpen('');
  const ready = () => { if (!isTouch()) box.current?.focus(); };

  const pick = picking({ ctx, catalog, latest, change, setLast, setProblem });
  useFastScan(box, options, pick);

  const [reasonBox, askReason] = useReason();
  const alone = catalog.settings.UnsavedNeedsApproval === false && !ticket.ticket;
  const { finish, cancel, takeOff } = useSaving({ store, run, me: till.me?.id, newId: () => ctx.id(), ticket, latest, change, clear, sums, account, goods, ask: alone ? askReason : ask, setLast, close });

  useHotkeys({
    F2: () => box.current?.focus(), F3: any ? () => setOpen('line') : null,
    PageDown: any ? () => change((now) => ({ current: stepLine(now, 1) })) : null, PageUp: any ? () => change((now) => ({ current: stepLine(now, -1) })) : null,
  });
  const total = sums.value?.totals.total ?? 0;
  const canPay = any && sums.ready && sums.value !== null && Boolean(till.shift);
  // Pay pressed right after the last scan waits for the total, so the key is never lost.
  const mayAsk = canPay || (any && !sums.ready && Boolean(till.shift));
  useEffect(() => { if ((open === 'pay' || open === 'layaway') && !mayAsk) close(); }, [open, mayAsk]);
  const pay = html`<${Button} main big disabled=${!mayAsk} hotkey="F9" onClick=${() => setOpen('pay')}>Pay<//>`;
  const actions = {
    onCustomer: () => setOpen('customer'), onDiscount: () => setOpen('discount'), onHold: () => setOpen('hold'), onHeld: () => setOpen('held'), onCancel: cancel, held: waiting.length,
    onDelivery: () => setOpen('delivery'), onLayaway: () => setOpen('layaway'),
  };
  const dialog = { store, ctx, run, staff: till.staff, me: till.me, ticket, change, sums, catalog, onHand, account, onClose: close };
  return html`<${Screen} title="Sell" wide sub=${till.shift ? `${till.shift.Drawer}, ${till.me?.Name ?? ctx.user.name}` : ''}
    main=${narrow && any && html`<div style=${{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 'var(--gap)' }}><div><span class="hint">${qty(itemsIn(sums.value?.lines ?? []))} items</span>
      <strong role="status" style=${{ display: 'block', fontSize: '1.75rem', lineHeight: 1.1 }}>${money(total)}</strong></div>${pay}</div>`}>
    <${ShiftNotice} ...${{ till, ctx, navigate }} />
    ${catalog.rates.length === 0 && html`<${Notice} tone="wait" title="The tax rates are not set yet" action=${html`<${Button} onClick=${() => navigate('setup-tax')}>Set the tax rates<//>`}>Nothing can be sold before the shop says whether it charges VAT.<//>`}
    <${WaitingNotice} store=${store} />
    ${keptFrom && any && html`<${Notice} tone="info" title="This sale was left open">It was begun ${showTime(keptFrom)} on this device and is not paid. Carry on with it, hold it, or cancel it.<//>`}
    <div style=${{ display: 'flex', flexWrap: 'wrap', gap: 'calc(var(--gap) * 3)', alignItems: 'flex-start' }}>
      <div style=${{ flex: '3 1 300px', minWidth: 0 }}><${Stack}>
        <${SearchPicker} label="Scan or type an item" value="" onValue=${() => {}} find=${find} onPick=${pick} clearOnPick inputRef=${box} placeholder="Barcode, code or name"
          hint=${narrow ? '3*rice is three of rice.' : 'F2 comes back here. 3*rice is three of rice. The last six digits of a barcode are enough.'} error=${problem} />
        ${any ? html`<${Lines} ...${{ ticket, sums, onHand, factors, line }} onOpen=${(key) => { change({ current: key }); setOpen('line'); }} />`
          : !last && html`<${Empty} title="Ready for the next customer" body=${waiting.length ? `Scan the first item, or take up a sale on hold.` : 'Scan the first item, or type part of its name.'} />`}
      <//></div>
      <div style=${{ flex: '2 1 270px', minWidth: 0, position: narrow ? 'static' : 'sticky', top: '16px' }}>
        ${last && !any ? html`<${LastSale} last=${last} onPrint=${() => setPrinting({ id: last.id })} onPaper=${(which) => setPrinting({ id: last.id, which })} onOpen=${() => navigate('pos-sale', { id: last.id })} actions=${actions} />`
          : html`<${TotalPanel} ...${{ ticket, sums, catalog, account, narrow, any, total, actions, pay }} />`}
      </div>
    </div>
    <${OpenDialog} ...${{ open, setOpen, dialog, line, waiting, canPay, finish, takeOff }} onHeld=${() => { clear(); close(); }} onLayaway=${(id) => { clear(); goods.afterSale(ticket.lines.map((l) => l.item)); navigate('pos-layaway', { id }); }} onTake=${(sale) => { setLast(null); clear(fromHeld(sale, catalog.options)); close(); }} />
    ${askBox}${reasonBox}
    ${printing && html`<${printing.which ? DeliveryPrint : SlipPrint} store=${store} ctx=${ctx} which=${printing.which} sale=${printing.id} onClose=${() => { setPrinting(null); ready(); }} />`}
  <//>`;
}

const linesText = ({ lines }) => lines.map((l) => `${qty(l.qty)} ${l.unitName} ${l.name} at ${money(l.price ?? l.first)}`).join('; ');

/** What a supervisor agreed to while the sale was open, written down when it is saved. */
function logOf(ticket, { total, otherDiscount }) {
  const prices = ticket.lines.filter(isChanged).map((l) => ({
    action: 'Price changed at the till', subject: l.name, reason: l.priceReason, approved: 'Discount', detail: `${qty(l.qty)} ${l.unitName} ${l.name}: ${money(l.price)} in place of ${money(l.keptPrice ?? l.first)}`,
  }));
  const { discount } = ticket;
  const promo = discount?.reason && { action: 'Discount given at the till', subject: `Sale of ${money(total, { currency: true })}`, reason: discount.reason, approved: 'Discount', detail: [discount.percentOff && `${qty(discount.percentOff)}% off`, `${money(otherDiscount, { currency: true })} less`].filter(Boolean).join(', ') };
  return [...prices, promo].filter(Boolean);
}
