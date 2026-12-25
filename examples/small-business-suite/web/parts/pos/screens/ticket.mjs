// The sale being rung up, before it is saved: plain data and functions, so that it can be kept as a draft and tested without a page.
import { dec, matchOptions, checkQuantity, money, qty as showQty } from '../../../shell/kit.mjs';

export const EMPTY = { lines: [], current: '', discount: null, customer: '', ticket: '', heldFor: '', heldDelivery: false, label: '', sale: '', approval: '', approved: '', delivery: null };

const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();

/** "3*4800" is three of 4800. Gives { qty, text, problem }. */
export function readScan(typed) {
  const at = typed.indexOf('*');
  if (at < 0) return { qty: '1', text: typed.trim() };
  const qty = typed.slice(0, at).trim();
  const problem = checkQuantity(qty, { required: true }) || (dec(qty).isZero() ? 'The quantity must be more than zero.' : '');
  return { qty, text: typed.slice(at + 1).trim(), problem };
}

const told = (title, sub) => [{ id: 'told', title, sub, disabled: true }];

/**
 * What the find box shows for a text. One exact code or barcode comes back alone and named by the text, which is what makes the box
 * take it when the scanner sends Enter before the list is drawn. A code two items share is never guessed.
 */
export function findItems(options, typed) {
  const { qty, text, problem } = readScan(typed);
  if (problem) return told(problem, 'Type a number, a star, then the item. 3* is three.');
  if (text === '') return qty === '1' ? options : told(`${showQty(qty)} of what?`, 'Scan the item, or type part of its name.');
  const exact = options.filter((o) => same(o.barcode, text) || same(o.itemCode, text));
  const hits = exact.length > 0 || !/^\d{6}$/.test(text) ? exact : options.filter((o) => o.barcode?.endsWith(text));
  const withQty = (o) => ({ ...o, qty });
  if (hits.length === 1) return [{ ...withQty(hits[0]), code: typed }];
  if (hits.length > 1) return [...told(`${hits.length} items have this code`, 'Choose the right one below.'), ...hits.map(withQty)];
  const found = matchOptions(options, text);
  return found.length > 0 ? found.map(withQty) : [{ id: 'missing', code: typed, title: `Nothing matches "${text}"`, sub: 'Check the code, or type part of the name.', missing: text }];
}

const joins = (line, option) => line.item === option.item && (line.unit ?? '') === (option.unit ?? '') && line.price === undefined && (line.keptPrice === undefined || dec(line.keptPrice).eq(dec(option.price)));

/** The newest line is the last one. Scanning an item again adds to its line and brings it to the front. */
export function addLine(ticket, option, key) {
  const known = ticket.lines.find((line) => joins(line, option));
  const line = known
    ? { ...known, qty: dec(known.qty).add(dec(option.qty)).toString() }
    : { key, item: option.item, unit: option.unit, name: option.name, unitName: option.unitName, first: option.price, qty: option.qty };
  return { lines: [...ticket.lines.filter((l) => l !== known), line], current: line.key };
}

/** The most there was of a line since it was typed or taken up. Only a changed quantity has to remember it. */
const mostOf = ({ most, qty }) => (most !== undefined && dec(most).cmp(dec(qty)) > 0 ? most : qty);
export const changeLine = (ticket, key, patch) => ({
  lines: ticket.lines.map((line) => (line.key === key ? { ...line, ...(patch.qty === undefined ? {} : { most: mostOf(line) }), ...patch } : line)), current: key,
});

/** A mistyped quantity is daily work and asks nobody, but each line that ends lower than it was is listed in Reports, Activity. */
export const loweredLog = ({ lines }) => lines.filter((line) => !dec(mostOf(line)).eq(dec(line.qty))).map((line) => {
  const price = line.price ?? line.first;
  const worth = dec(mostOf(line)).sub(dec(line.qty)).mul(dec(price)).round(2);
  return { action: 'Quantity lowered on a sale', subject: line.name, detail: `${line.name}: from ${showQty(mostOf(line))} to ${showQty(line.qty)} ${line.unitName} at ${money(price)}. ${money(worth, { currency: true })} less` };
});

/** `sale` is the id the sale will have, so that what was noted about the line is found again with it. Nothing is left of a sale without lines, an approval included. */
export function takeOffLine(ticket, key, sale = '') {
  const lines = ticket.lines.filter((line) => line.key !== key);
  const left = { lines, current: lines.at(-1)?.key ?? '' };
  if (ticket.ticket) return left;
  return lines.length > 0 ? { ...left, sale: ticket.sale || sale } : { ...left, sale: '', approval: '', approved: '' };
}

export const currentLine = (ticket) => ticket.lines.find((line) => line.key === ticket.current) ?? ticket.lines.at(-1) ?? null;

/** One line up or down as they are shown, newest first. */
export function stepLine(ticket, by) {
  const at = ticket.lines.indexOf(currentLine(ticket)) - by;
  return ticket.lines[Math.min(ticket.lines.length - 1, Math.max(0, at))]?.key ?? '';
}

/** Another customer lives somewhere else, so the delivery is filled in again for them. */
export const withCustomer = (ticket, customer) => ({ customer, delivery: customer === ticket.customer ? ticket.delivery : null });

export const isChanged = (line) => line.price !== undefined && !dec(line.price).eq(dec(line.keptPrice ?? line.first));

/** A held entry keeps its customer and its delivery, so a sale that lost one of them is saved as a new sale. */
export const isNewSale = (ticket) => Boolean(ticket.ticket && ((ticket.heldFor && !ticket.customer) || (ticket.heldDelivery && !ticket.delivery)));

/** Whether what is taken off (`cut`) still has to be agreed to. The approval of a held sale is not for the new sale it may become. */
export function needsApproval(ticket, cut) {
  if (dec(cut || 0).isZero()) return false;
  return isNewSale(ticket) || !ticket.approval || dec(cut).cmp(dec(ticket.approved || 0)) > 0;
}

/** What the commands take. "None" is said outright: a held sale would otherwise fall back on the discount it was held with. */
export const toInput = (ticket, cashier) => ({
  lines: ticket.lines.map(({ item, unit, qty, price, keptPrice, priceReason }) => ({ item, unit, qty, price, keptPrice, priceReason })),
  discount: ticket.discount ?? { kind: 'None' }, id: (!ticket.ticket && ticket.sale) || undefined, approval: ticket.approval || undefined, customer: ticket.customer || undefined, cashier: cashier || undefined, delivery: ticket.delivery,
});

/** A held sale back on the screen, at the prices first given. */
export function fromHeld(sale, options) {
  const { lines, discount, approval } = sale.Basket;
  const shown = lines.map((line, index) => {
    const option = options.find((o) => o.item === line.item && (o.unit ?? '') === (line.unit ?? ''));
    const isFirst = dec(line.price).eq(dec(line.keptPrice));
    return { key: `held-${index}`, item: line.item, unit: line.unit, name: option?.name ?? 'Item', unitName: option?.unitName ?? '', first: line.keptPrice, keptPrice: line.keptPrice, price: isFirst ? undefined : line.price, priceReason: line.priceReason, qty: String(line.qty) };
  });
  return {
    ...EMPTY, lines: shown, current: shown.at(-1)?.key ?? '', discount: discount && discount.kind !== 'None' ? discount : null, approval: approval?.id ?? '', approved: String(approval?.amount ?? ''),
    customer: sale.Customer ?? '', heldFor: sale.Customer ?? '', ticket: sale.id, label: sale.Label ?? '', heldDelivery: Boolean(sale.DeliverTo), delivery: sale.DeliverTo ? { to: sale.DeliverTo, on: sale.DeliverOn ?? '', note: sale.DeliveryNote ?? '' } : null,
  };
}

const MOST_STEPS = 100;
/** A sale is saved in one go of at most a hundred steps, three for each line with stock. Said before the customer stands at the end of the line. */
export const isNearlyFull = (ticket, tracked) => ticket.lines.reduce((steps, line) => steps + (tracked(line.item) ? 3 : 1), 14) > MOST_STEPS - 6;
