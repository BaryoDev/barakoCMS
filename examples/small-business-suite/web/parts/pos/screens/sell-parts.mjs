import { html, Button, Notice, Panel, Row, Stack, StatusTag, dec, money, qty, showDate, sum, useLoad } from '../../../shell/kit.mjs';
import { vatSummary } from '../reports/sales.mjs';
import { discountOf } from '../commands/pricing.mjs';
import { owedOnAccount } from '../../shared/credit.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { saysVat } from './catalog.mjs';
import { DISCOUNT_KINDS, above, customerName, itemsIn, vatRows } from './common.mjs';
import { DeliveryButtons } from './delivery-papers.mjs';
import { isChanged } from './ticket.mjs';

/** Who buys, and how much more may be put on their account. */
export function useAccount(store, id) {
  const read = useLoad(async () => {
    if (!id) return null;
    const [entry, { owed }] = await Promise.all([store.get(id), owedOnAccount(store, id)]);
    const { CreditLimit } = entry.data;
    const limit = CreditLimit === undefined || CreditLimit === null ? null : dec(CreditLimit);
    return { id, name: customerName(entry.data), phone: entry.data.Phone ?? '', address: entry.data.Address ?? '', owed, limit, room: limit && limit.sub(owed), days: entry.data.DaysToPay ?? null };
  }, [store, id]);
  const known = read.value?.id === id ? read.value : null;
  return { name: '', address: '', owed: null, limit: null, room: null, days: null, ...known, loading: Boolean(id) && !known, error: read.error };
}

export function creditText({ limit, room, owed }) {
  if (!owed) return '';
  if (!limit) return `No credit limit yet. Each sale on account needs the owner or a supervisor. Owes ${owed.isZero() ? 'nothing' : money(owed)}.`;
  return `Credit limit ${money(limit)}, ${above(room) ? `${money(room)} left` : 'nothing left'}.`;
}

const lineStyle = (here) => ({
  display: 'grid', gridTemplateColumns: 'minmax(0, 1fr) auto', gap: '0 16px', width: '100%', textAlign: 'left', padding: '10px 12px', border: 0, borderBottom: '1px solid var(--line)', color: 'inherit', font: 'inherit', cursor: 'pointer',
  background: here ? 'var(--sea-tint)' : 'none', boxShadow: here ? 'inset 4px 0 0 var(--sea)' : 'none',
});
const small = { color: 'var(--muted)', fontSize: '0.9375rem' };
const right = { textAlign: 'right', fontVariantNumeric: 'tabular-nums', whiteSpace: 'nowrap' };

const lessOf = (shown) => dec(shown.LessVat || 0).add(discountOf(shown));
const kindText = (shown) => (shown.DiscountKind === 'None' ? '' : ` ${DISCOUNT_KINDS[shown.DiscountKind] ?? shown.DiscountKind}`);

/** How much of the item this sale takes, over all its units, against what the shop has. */
function shortOf(ticket, options, onHand, item) {
  const held = onHand(item);
  if (held === null) return '';
  const factorOf = (line) => options.get(`${line.item}|${line.unit ?? ''}`) ?? 1;
  const wanted = sum(ticket.lines.filter((l) => l.item === item).map((l) => dec(l.qty).mul(dec(factorOf(l)))));
  if (wanted.cmp(dec(held)) <= 0) return '';
  return above(held) ? `Only ${qty(held)} on hand` : 'None on hand';
}

export function Lines({ ticket, sums, onHand, factors, line: here, onOpen }) {
  const shown = sums.ready ? sums.value?.lines : null;
  const rows = ticket.lines.map((line, i) => ({ line, now: shown?.[i] })).reverse();
  return html`<div><div style=${{ ...small, display: 'flex', justifyContent: 'space-between', padding: '0 12px 4px' }}><span>Newest first. Press a line to change it.</span><span>Amount</span></div>
    <ul aria-label="Items in this sale" style=${{ listStyle: 'none', margin: 0, padding: 0, borderTop: '1px solid var(--line-strong)' }}>${rows.map(({ line, now }) => {
      const less = now ? lessOf(now) : dec(0);
      const short = shortOf(ticket, factors, onHand, line.item);
      return html`<li key=${line.key}><button type="button" style=${lineStyle(line === here)} aria-current=${line === here ? 'true' : undefined} onClick=${() => onOpen(line.key)}>
        <strong style=${{ overflowWrap: 'anywhere' }}>${line.name}</strong><strong style=${right}>${now ? money(now.LineTotal) : ''}</strong>
        <span style=${small}>${qty(line.qty)} ${line.unitName} x ${money(now?.UnitPrice ?? line.price ?? line.first)}${isChanged(line) && html` <s>${money(line.keptPrice ?? line.first)}</s>`}</span>
        <span style=${{ ...small, ...right }}>${!less.isZero() && `less ${money(less)}${kindText(now)}`}</span>
        ${short && html`<span style=${{ gridColumn: '1 / -1', marginTop: '4px' }}><${StatusTag} tone="wait">${short}<//></span>`}
      </button></li>`;
    })}</ul></div>`;
}

/** A return keeps the prices as they were paid, discount already off, so its discount is not a step of the sum. */
export function totalRows(lines, { isReturn = false, saysVat = true } = {}) {
  const v = vatSummary(lines);
  const vat = vatRows(v, saysVat);
  if (isReturn) return [['Value of the goods', v.total, 'total'], ...vat];
  const cut = [[`Discount by law`, v.statutoryDiscount], ['Other discount', v.otherDiscount], ['VAT taken off', v.lessVat]].filter(([, amount]) => !dec(amount).isZero()).map(([label, amount]) => [label, dec(amount).neg()]);
  return [['Before discount', sum(lines.map((l) => l.Gross))], ...cut, ['To pay', v.total, 'total'], ...vat];
}

const discountText = (d) => (d.id ? `${DISCOUNT_KINDS[d.kind]}, ID ${d.id}` : `${DISCOUNT_KINDS[d.kind] ?? d.kind}, ${d.percentOff ? `${qty(d.percentOff)}%` : money(d.amountOff)} off`);

function Actions({ any, actions }) {
  return html`<${Row}>
    ${any && html`<${Button} hotkey="F7" onClick=${actions.onHold}>Hold<//>`}
    <${Button} hotkey="F8" onClick=${actions.onHeld}>On hold (${actions.held})<//>
    ${any && html`<${Button} onClick=${actions.onLayaway}>Layaway<//>`}
    ${any && html`<${Button} quiet icon="trash" hotkey="F10" onClick=${actions.onCancel}>Cancel sale<//>`}
  <//>`;
}

export function TotalPanel({ ticket, sums, catalog, account, narrow, any, total, actions, pay }) {
  const lines = sums.value?.lines ?? [];
  return html`<${Stack}>
    ${!narrow && html`<section aria-label="Total to pay" style=${{ background: 'var(--sunk)', borderRadius: 'var(--radius)', padding: '16px', display: 'grid', gap: '12px' }}>
      <div><span style=${small}>To pay${any ? `, ${qty(itemsIn(lines))} items` : ''}</span><strong role="status" style=${{ display: 'block', fontSize: '3rem', lineHeight: 1.05, fontVariantNumeric: 'tabular-nums' }}>${money(total)}</strong></div>${pay}</section>`}
    ${sums.error && html`<${Notice} tone="bad" live title="This sale cannot be added up">${sums.error.message}<//>`}
    ${(sums.value?.warnings ?? []).map((text) => html`<${Notice} key=${text} tone="info">${text}<//>`)}
    <div style=${{ display: 'grid', gap: 'var(--gap)' }}>
      <div style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '12px' }}><span><strong>${account.name || (account.loading ? '...' : 'Walk-in customer')}</strong>
        ${creditText(account) && html`<br /><span style=${small}>${creditText(account)}</span>`}</span><span style=${{ flex: 'none' }}><${Button} hotkey="F6" onClick=${actions.onCustomer}>Customer<//></span></div>
      <div style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '12px' }}><span>${ticket.discount ? html`<strong>${discountText(ticket.discount)}</strong>` : 'No discount'}</span>
        <${Button} hotkey="F4" disabled=${!any} onClick=${actions.onDiscount}>Discount<//></div>
      <div style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '12px' }}><span>${ticket.delivery ? html`<strong>Deliver ${ticket.delivery.on ? showDate(ticket.delivery.on, 'short') : ''}</strong><br /><span style=${small}>${ticket.delivery.to}</span>` : 'Not for delivery'}</span>
        <${Button} disabled=${!any} onClick=${actions.onDelivery}>Delivery<//></div>
    </div>
    ${lines.length > 0 && html`<${Sums} label="How the total is made up" rows=${totalRows(lines, { saysVat: saysVat(catalog, lines) })} />`}
    <${Actions} any=${any} actions=${actions} />
  <//>`;
}

/** What the cashier still needs of the sale just finished: the change and the paper. It goes away with the first item of the next customer. */
export function LastSale({ last, onPrint, onPaper, onOpen, actions }) {
  const change = above(last.change);
  return html`<${Stack}><${Panel} title=${last.queued ? 'Sale kept on this device' : `Sale ${last.number ?? ''} saved`}>
    <div role="status"><span style=${small}>${change ? 'Give change' : 'No change to give'}</span>
      ${change && html`<strong style=${{ display: 'block', fontSize: '3.25rem', lineHeight: 1.05, fontVariantNumeric: 'tabular-nums' }}>${money(last.change)}</strong>`}
      <p>Total ${money(last.total, { currency: true })}.${above(last.onAccount) ? ` ${money(last.onAccount, { currency: true })} is on the account of ${last.customer}.` : ''}</p></div>
    ${last.queued && html`<${Notice} tone="wait" title="Waiting to be sent">The server does not have this sale yet. It is safe on this device, which sends it by itself. Do not enter it a second time. It gets its number when it is sent.<//>`}
    ${(last.warnings ?? []).map((text) => html`<${Notice} key=${text} tone="wait">${text}<//>`)}
    <${Row}><${Button} icon="print" hotkey="F9" onClick=${onPrint}>Print the slip<//>${last.delivery && html`<${DeliveryButtons} onOpen=${onPaper} />`}<${Button} quiet onClick=${onOpen}>Open this sale<//><//>
  <//><${Actions} any=${false} actions=${actions} /><//>`;
}
