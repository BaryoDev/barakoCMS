// What the stock screens show, put together from the reports. The figures themselves come from the reports and the ledger, never from here.
import { ZERO, addDays, between, byId, daysBetween, dec, isBlank, listAll, listNewest, nameFrom, namedBy, orZero, stored, sumOf } from '../commands/common.mjs';
import { CORRECTIONS, movements, onHand, stockBetween, withoutCounterpart } from '../ledger.mjs';
import { lastBought, payables, purchaseOrders, reorder, stockOnHand } from '../reports.mjs';
import { paidForOne } from '../../shared/item-cost.mjs';
import { withoutApprover } from '../../hotel/commands/approvals.mjs';
import { inLarger, readLists } from './common.mjs';

const groupBy = (rows, keyOf) => {
  const groups = new Map();
  for (const row of rows) groups.set(keyOf(row), [...(groups.get(keyOf(row)) ?? []), row]);
  return groups;
};

const BOUGHT_LATELY = 2000;
/** The last lines of deliveries, enough to suggest a cost for what is bought often. */
export const boughtLately = (store) => listNewest(store, 'receiptLine', { limit: BOUGHT_LATELY });

/** What was paid for one the last time an item was bought, as the cost on the item is written. */
export function lastCosts(receiptLines) {
  const costs = new Map();
  for (const line of receiptLines) if (!line.ReturnOf && !costs.has(line.Item)) costs.set(line.Item, paidForOne(line).round(4).toNumber());
  return costs;
}

/** How many of an item are still to come on approved orders, in its smallest unit. */
const toCome = (orders) => new Map([...groupBy(orders.flatMap((o) => o.lines), (line) => line.Item)].map(([item, lines]) => [item, sumOf(lines, (line) => dec(line.left).mul(line.Factor))]));

function markOf({ item, here, total, one }) {
  if (here.cmp(0) < 0) return { tone: 'bad', words: 'Below zero' };
  if (total.cmp(0) <= 0) return { tone: 'wait', words: 'None left' };
  if (!isBlank(item.ReorderLevel) && total.cmp(item.ReorderLevel) <= 0) return { tone: 'wait', words: 'Low' };
  return one && here.isZero() ? { tone: 'info', words: 'None here' } : null;
}

/** Every item that is kept in stock, also one that was never here. Low is judged on all places together, because that is what an order would be for. */
export async function readStock(store, { location, date }) {
  const [sheet, lists, categories, orders] = await Promise.all([stockOnHand(store, { date }), readLists(store), listAll(store, 'itemCategory'), purchaseOrders(store)]);
  const held = groupBy(sheet.rows, (row) => row.item);
  const coming = toCome(orders.rows);
  const named = byId(categories);
  const boxes = groupBy(lists.units, (unit) => unit.Item);
  const rows = lists.items.filter((item) => item.TrackStock).map((item) => {
    const levels = held.get(item.id) ?? [];
    const chosen = location ? levels.filter((row) => row.location === location) : levels;
    const [total, here, value] = [sumOf(levels, 'qty'), sumOf(chosen, 'qty'), sumOf(chosen, 'value')];
    const onOrder = coming.get(item.id) ?? ZERO;
    const mark = markOf({ item, here, total, one: Boolean(location) });
    return {
      id: item.id, item, code: item.Code, barcode: item.Barcode ?? '', boxes: (boxes.get(item.id) ?? []).map((unit) => unit.Barcode).filter(Boolean).join(' '), name: item.Name, unit: item.Unit, category: named.get(item.Category)?.Name ?? '', categoryId: item.Category ?? '', here: here.toNumber(), larger: inLarger(here, item, lists.units),
      by: Object.fromEntries(levels.map((row) => [row.location, row.qty])), reserved: sumOf(chosen, 'reserved').toNumber(), onOrder: onOrder.toNumber(), expected: total.add(onOrder).toNumber(), reorderLevel: item.ReorderLevel ?? null, mark,
      isLow: Boolean(mark) && mark.words !== 'None here', cost: here.cmp(0) > 0 ? value.div(here).round(4).toNumber() : levels.find((row) => row.average > 0)?.average ?? item.Cost ?? null, value: stored(value), price: item.Price ?? null, priceValue: stored(here.mul(item.Price ?? 0)),
    };
  }).filter((row) => !row.item.Inactive || row.here !== 0);
  return { rows, lists, categories: categories.sort((a, b) => (a.Sort ?? 999) - (b.Sort ?? 999)), };
}

/** What a person types into a stock form is compared with this: on hand by item, in one place. */
export async function readHere(store, location) {
  const rows = await onHand(store, { location });
  return new Map(rows.filter((row) => row.location?.id === location).map((row) => [row.item.id, { qty: row.qty.toNumber(), average: row.average.toNumber() }]));
}

/** Items to buy, with those already on an order that nobody approved yet. */
export async function readReorder(store) {
  const [list, lists, drafts, bought] = await Promise.all([reorder(store), readLists(store), purchaseOrders(store, { state: 'Draft' }), boughtLately(store)]);
  const seen = new Set(bought.filter((line) => !line.ReturnOf).map((line) => line.Item));
  // What was not bought lately and is low now is looked for by itself.
  bought.push(...(await Promise.all(list.rows.filter((row) => !seen.has(row.item)).map((row) => lastBought(store, row.item)))).filter(Boolean));
  const waiting = new Map(drafts.rows.flatMap((order) => order.lines.map((line) => [line.Item, order.Number])));
  const lastSupplier = new Map([...bought].reverse().filter((line) => !line.ReturnOf).map((line) => [line.Item, line.Supplier]));
  return { rows: list.rows.map((row) => ({ ...row, id: row.item, draft: waiting.get(row.item) ?? '' })), lists, costs: lastCosts(bought), lastSupplier, waiting };
}

/** Orders in these states: { supplier, id, newest } as purchaseOrders takes them. */
export async function readOrders(store, states, only = {}) {
  const [lists, places] = await Promise.all([Promise.all(states.map((state) => purchaseOrders(store, { state, ...only }))), listAll(store, 'location')]);
  const place = byId(places);
  const rows = lists.flatMap((list) => list.rows).map((order) => ({ ...order, place: place.get(order.Location)?.Name ?? '', received: stored(sumOf(order.lines, (line) => dec(line.UnitCost).mul(line.received).round(2))), left: sumOf(order.lines, 'left').toNumber() }));
  return { rows: rows.sort((a, b) => (a.Number < b.Number ? 1 : -1)), capped: lists.some((list) => list.capped) };
}

export async function readOrder(store, id) {
  const entry = await store.get(id);
  if (entry?.type?.toLowerCase() !== 'purchaseorder') return null;
  const [{ rows: [order] }, lists, receipts] = await Promise.all([readOrders(store, [entry.state], { id }), readLists(store), readReceipts(store, { order: id })]);
  const items = byId(lists.items);
  return { order: { ...order, lines: order.lines.map((line) => ({ ...line, item: items.get(line.Item) })) }, lists, receipts: receipts.rows };
}

/** Deliveries and goods sent back, newest first, with their lines: those of { from, to }, of a supplier (the newest so many), of an order, or the ones with these ids. */
export async function readReceipts(store, { from, to, supplier, newest, order: ofOrder, ids } = {}) {
  const where = { ...(from && { BusinessDate: { gte: from, lte: to } }), ...(supplier && { Supplier: supplier }), ...(ofOrder && { Order: ofOrder }) };
  const receipts = ids ? [...(await namedBy(store, 'receipt', ids)).values()] : newest ? await listNewest(store, 'receipt', { where, limit: newest }) : await listAll(store, 'receipt', { where });
  const since = receipts.capped && receipts.map((row) => row.BusinessDate).sort()[0];
  // A line has the day and the supplier of its delivery, but not its order.
  const isListed = !ids && !ofOrder;
  const [lines, returned] = await Promise.all([
    isListed ? listAll(store, 'receiptLine', { where: { ...where, ...(since && { BusinessDate: { gte: since } }) } }) : Promise.all(receipts.map((receipt) => listAll(store, 'receiptLine', { where: { Receipt: receipt.id } }))).then((lists) => lists.flat()),
    listAll(store, 'receiptLine', { where: { ReturnOf: { ne: '' }, ...(supplier && { Supplier: supplier }) } }),
  ]);
  const [place, staff] = [byId(await listAll(store, 'location')), byId(await listAll(store, 'staff'))];
  const [supplierOf, order, item] = await Promise.all([
    namedBy(store, 'supplier', receipts.map((row) => row.Supplier)), namedBy(store, 'purchaseOrder', receipts.map((row) => row.Order)), namedBy(store, 'item', lines.map((line) => line.Item)),
  ]);
  const back = new Map([...groupBy(returned, (line) => line.ReturnOf)].map(([id, list]) => [id, sumOf(list, 'Qty').neg()]));
  const own = groupBy(lines, (line) => line.Receipt);
  const rows = receipts.map((receipt) => {
    const list = (own.get(receipt.id) ?? []).reverse().map((line) => {
      const gone = back.get(line.id) ?? ZERO;
      return { ...line, item: item.get(line.Item), name: nameFrom(item, line.Item), code: item.get(line.Item)?.Code ?? '', back: gone.toNumber(), canGoBack: dec(line.Qty).sub(gone).toNumber() };
    });
    return {
      ...receipt, supplier: supplierOf.get(receipt.Supplier), supplierName: nameFrom(supplierOf, receipt.Supplier), place: place.get(receipt.Location)?.Name ?? '', orderNumber: order.get(receipt.Order)?.Number ?? '',
      receivedBy: staff.get(receipt.ReceivedBy)?.Name ?? '', lines: list, total: stored(sumOf(list, 'LineTotal')), isReturn: receipt.Kind === 'Return', someBack: list.some((line) => line.back > 0),
    };
  });
  return { rows, capped: Boolean(receipts.capped) };
}

/** One delivery or return, with the returns that sent goods of it back: { receipt, backs }, or null. */
export async function readReceiptWithBacks(store, id) {
  const { rows: [receipt] } = await readReceipts(store, { ids: [id] });
  if (!receipt) return null;
  const gone = await Promise.all(receipt.lines.filter((line) => line.back > 0).map((line) => listAll(store, 'receiptLine', { where: { ReturnOf: line.id } })));
  const ids = gone.flat().map((line) => line.Receipt);
  return { receipt, backs: ids.length > 0 ? (await readReceipts(store, { ids })).rows : [] };
}

/** Suppliers with what is owed, `unnamed` with what is owed to nobody in particular, and what is still to come on open orders at the cost of the order. */
export async function readSuppliers(store, ctx) {
  const [suppliers, orders, owed] = await Promise.all([listAll(store, 'supplier'), readOrders(store, ['Approved']), store.can('read', 'supplierPayment') ? payables(store, {}, ctx) : null]);
  const open = groupBy(orders.rows, (order) => order.Supplier);
  const late = (bill) => stored(dec(bill.total).sub(bill.notDue));
  const rows = suppliers.map((supplier) => {
    const mine = open.get(supplier.id) ?? [];
    const bill = owed?.rows.find((row) => row.supplier === supplier.id);
    const [ordered, received] = [sumOf(mine, 'total'), sumOf(mine, 'received')];
    const left = sumOf(mine.flatMap((o) => o.lines), (line) => dec(line.left).mul(line.UnitCost).round(2));
    return { ...supplier, ordered: stored(ordered), received: stored(received), toCome: stored(left), owed: bill?.total ?? 0, late: bill ? late(bill) : 0, bills: bill?.bills ?? [] };
  });
  const nobody = owed?.rows.find((row) => !row.supplier);
  const unnamed = { owed: nobody?.total ?? 0, late: nobody ? late(nobody) : 0, bills: nobody?.bills ?? [] };
  return { rows: rows.sort((a, b) => a.Name.localeCompare(b.Name)), unnamed, seesMoney: Boolean(owed) };
}

/** The note of a count and what was written when it was posted. The second starts from the first, so it is not said twice. */
const oneNote = (first, then) => (then && first && then.includes(first) ? then : [first, then].filter(Boolean).join('. '));

/** Who posted a count, and what was written about its differences. */
export async function readPosting(store, count, staff) {
  if (count.state !== 'Posted') return { by: '', note: count.Note ?? '' };
  const [moves, notes] = await Promise.all([listAll(store, 'stockMove', { where: { SourceId: count.id, Kind: 'Count' } }), store.can('read', 'auditNote') ? listAll(store, 'auditNote', { where: { SubjectId: count.id } }) : []]);
  const said = notes.find((note) => note.Action === 'Count posted');
  const by = staff.find((row) => row.id === said?.Staff) ?? staff.find((row) => row.UserId && row.UserId === moves[0]?.EnteredBy);
  return { by: by?.Name ?? '', note: oneNote(count.Note, withoutApprover(said?.Detail)) };
}

/** What was written when something was saved on these days. The moment of a note is in another time zone, and a shift can be of the day before. */
const notesAround = (store, { from, to }) => (store.can('read', 'auditNote') ? listAll(store, 'auditNote', { where: { At: { gte: addDays(from, -2), lte: addDays(to, 3) } } }) : []);

/** Counts, adjustments and what was taken for use on these days, and what names something that is not there: `papers` one row for each time somebody saved, `lines` one row for each item. */
export async function readAdjustments(store, { from, to }) {
  const mayRead = (type) => store.definition(type) && store.can('read', type);
  const [moves, counts, items, places, staff, notes, corrections] = await Promise.all([
    movements(store, { from, to }), between(store, 'stockCount', { from, to }), listAll(store, 'item'), listAll(store, 'location'), listAll(store, 'staff'), notesAround(store, { from, to }),
    mayRead('stockCorrection') ? between(store, 'stockCorrection', { from, to }) : [],
  ]);
  const [item, place, person, count, correction] = [items, places, staff, counts, corrections].map(byId);
  const alone = await withoutCounterpart(store, moves);
  const signedIn = new Map(staff.filter((row) => row.UserId).map((row) => [row.UserId, row]));
  const said = new Map(notes.filter((note) => note.SubjectId).map((note) => [note.SubjectId, note]));
  const lines = moves.filter((move) => CORRECTIONS.has(move.kind) || alone.has(move.id)).map((move) => {
    const source = move.kind === 'Count' ? count.get(move.parent) : null;
    const paper = source ?? (move.kind === 'Adjust' ? correction.get(move.parent) : null);
    const note = said.get(source?.id ?? move.id);
    const poster = (person.get(note?.Staff) ?? signedIn.get(move.by))?.Name ?? '';
    const cost = move.qty.isZero() ? ZERO : move.value.div(move.qty).round(4);
    return {
      id: move.id, paper: paper?.id ?? `${alone.has(move.id) ? move.id : ''}${move.kind}|${move.at}|${move.location}|${move.reason}|${move.note}`, date: move.date, at: move.at, kind: move.kind, alone: alone.has(move.id), number: paper?.Number ?? '', reason: move.reason, note: source ? oneNote(source.Note, note?.Detail) : move.note,
      itemId: move.item, code: item.get(move.item)?.Code ?? '', name: item.get(move.item)?.Name ?? '', unit: item.get(move.item)?.Unit ?? '', place: place.get(move.location)?.Name ?? '',
      before: move.after.sub(move.qty).toNumber(), after: move.after.toNumber(), qty: move.qty.toNumber(), cost: cost.toNumber(), value: stored(move.value), person: person.get(source?.CountedBy ?? paper?.Staff)?.Name ?? poster, poster: source ? poster : '', counter: person.get(source?.CountedBy)?.Name ?? '',
    };
  }).sort((a, b) => (a.at < b.at ? 1 : a.at > b.at ? -1 : 0));
  const papers = [...groupBy(lines, (line) => line.paper)].map(([id, list]) => ({ ...list[0], id, person: list.find((line) => line.person)?.person ?? '', count: list.length, value: stored(sumOf(list, 'value')), lines: list }));
  return { papers, lines };
}

const TRANSFERS_SHOWN = 100;

/** Goods moved from one place to another, the newest first and no more than are looked at. */
export async function readTransfers(store) {
  const [transfers, places, items, staff] = await Promise.all([listNewest(store, 'stockTransfer', { limit: TRANSFERS_SHOWN }), listAll(store, 'location'), listAll(store, 'item'), listAll(store, 'staff')]);
  const moves = (await Promise.all(transfers.map((row) => listAll(store, 'stockMove', { where: { SourceId: row.id, Kind: 'TransferIn' } })))).flat();
  const [place, item, person] = [places, items, staff].map(byId);
  const own = groupBy(moves, (move) => move.SourceId);
  const rows = transfers.map((row) => {
    const lines = (own.get(row.id) ?? []).map((move) => ({ id: move.id, item: move.Item, name: item.get(move.Item)?.Name ?? '', unit: item.get(move.Item)?.Unit ?? '', qty: dec(move.StockQty).toNumber(), value: orZero(move.StockValue).toNumber() }));
    return { ...row, from: place.get(row.From)?.Name ?? '', to: place.get(row.To)?.Name ?? '', person: person.get(row.Staff)?.Name ?? '', lines, count: lines.length, value: stored(sumOf(lines, 'value')) };
  });
  return { rows, capped: transfers.capped };
}

const IN_OUT = { Receipt: 'bought', SupplierReturn: 'bought', Sale: 'sold', SaleReturn: 'sold', SaleVoid: 'sold', TransferOut: 'moved', TransferIn: 'moved' };

/** What every item had at the start, what came and went, and what it had at the end of these days, all places together. */
export async function stockMovement(store, { from, to }) {
  const [{ levels: all, start, moves }, items] = await Promise.all([stockBetween(store, { from, to }), listAll(store, 'item')]);
  const [own, inside] = [groupBy(all, (level) => level.Item), groupBy(moves, (move) => move.item)];
  const rows = items.filter((item) => own.has(item.id) || (item.TrackStock && !item.Inactive)).map((item) => {
    const mine = inside.get(item.id) ?? [];
    const part = (kind) => sumOf(mine.filter((move) => (IN_OUT[move.kind] ?? 'other') === kind), 'qty').toNumber();
    const first = (own.get(item.id) ?? []).map(({ id }) => start(id));
    return {
      id: item.id, code: item.Code, name: item.Name, unit: item.Unit, start: sumOf(first, 'qty').toNumber(), bought: part('bought'), sold: dec(part('sold')).neg().toNumber(), other: dec(part('other')).add(part('moved')).toNumber(),
      end: sumOf(first, 'qty').add(sumOf(mine, 'qty')).toNumber(), value: stored(sumOf(first, 'value').add(sumOf(mine, 'value'))), moves: mine.length,
    };
  });
  return { rows: rows.sort((a, b) => a.name.localeCompare(b.name)), moved: rows.filter((row) => row.moves > 0).length };
}

/** Goods that both came and expired longer ago than this many days are no longer on any shelf. */
export const EXPIRED_SHOWN = 365;

/**
 * Delivered goods that have an expiry date, the soonest first, less what of that line went back to the supplier. Nothing tells which pieces were sold, so
 * `onHand` is what is left of the item in that place, of every delivery together.
 */
export async function readExpiry(store, today) {
  const since = addDays(today, -EXPIRED_SHOWN);
  const [dated, cameExpired, returned, suppliers, items, places, stock] = await Promise.all([
    listAll(store, 'receiptLine', { where: { ExpiresOn: { gte: since } } }), listAll(store, 'receiptLine', { where: { BusinessDate: { gte: since }, ExpiresOn: { gte: '1900-01-01', lt: since } } }), listAll(store, 'receiptLine', { where: { ReturnOf: { ne: '' } } }), ...['supplier', 'item', 'location'].map((type) => listAll(store, type)), onHand(store),
  ]);
  const lines = [...dated, ...cameExpired];
  const receipt = await namedBy(store, 'receipt', lines.map((line) => line.Receipt));
  const [supplier, item, place] = [suppliers, items, places].map(byId);
  const back = groupBy(returned, (line) => line.ReturnOf);
  const left = new Map(stock.map((row) => [`${row.item.id}|${row.location.id}`, row.qty]));
  const rows = lines.filter((line) => line.ExpiresOn && !line.ReturnOf).map((line) => {
    const of = item.get(line.Item);
    return {
      id: line.id, receipt: line.Receipt, item: line.Item, expires: line.ExpiresOn, days: daysBetween(today, line.ExpiresOn), lot: line.Lot ?? '', name: of?.Name ?? '', code: of?.Code ?? '', unit: line.Unit,
      qty: dec(line.Qty).add(sumOf(back.get(line.id) ?? [], 'Qty')).toNumber(), smallest: of?.Unit ?? '', onHand: (left.get(`${line.Item}|${line.Location}`) ?? ZERO).toNumber(), place: place.get(line.Location)?.Name ?? '',
      supplier: nameFrom(supplier, line.Supplier), number: receipt.get(line.Receipt)?.Number ?? '', delivered: line.BusinessDate,
    };
  }).filter((row) => row.qty > 0);
  return { rows: rows.sort((a, b) => a.days - b.days || a.name.localeCompare(b.name)) };
}
