// What the stock screens show, put together from the reports. The figures themselves come from the reports and the ledger, never from here.
import { ZERO, addDays, between, byId, daysBetween, dec, isBlank, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { CORRECTIONS, movements, onHand, withoutCounterpart } from '../ledger.mjs';
import { payables, purchaseOrders, reorder, stockOnHand } from '../reports.mjs';
import { withoutApprover } from '../../hotel/commands/approvals.mjs';
import { inLarger, readLists } from './common.mjs';

const groupBy = (rows, keyOf) => {
  const groups = new Map();
  for (const row of rows) groups.set(keyOf(row), [...(groups.get(keyOf(row)) ?? []), row]);
  return groups;
};

/** What an item cost the last time it was bought, for one of its smallest unit. */
export function lastCosts(receiptLines) {
  const costs = new Map();
  for (const line of receiptLines) if (!line.ReturnOf && !costs.has(line.Item)) costs.set(line.Item, dec(line.LineTotal).div(dec(line.Qty).mul(line.Factor)).round(4).toNumber());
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
      isLow: Boolean(mark) && mark.words !== 'None here', cost: here.cmp(0) > 0 ? value.div(here).round(4).toNumber() : item.Cost ?? null, value: stored(value), price: item.Price ?? null, priceValue: stored(here.mul(item.Price ?? 0)),
    };
  }).filter((row) => !row.item.Inactive || row.here !== 0);
  return { rows, lists, categories: categories.sort((a, b) => (a.Sort ?? 999) - (b.Sort ?? 999)), capped: Boolean(sheet.capped || orders.capped) };
}

/** What a person types into a stock form is compared with this: on hand by item, in one place. */
export async function readHere(store, location) {
  const rows = await onHand(store, { location });
  return new Map(rows.filter((row) => row.location?.id === location).map((row) => [row.item.id, { qty: row.qty.toNumber(), average: row.average.toNumber() }]));
}

/** Items to buy, with those already on an order that nobody approved yet. */
export async function readReorder(store) {
  const [list, lists, drafts, bought] = await Promise.all([reorder(store), readLists(store), purchaseOrders(store, { state: 'Draft' }), listAll(store, 'receiptLine')]);
  const waiting = new Map(drafts.rows.flatMap((order) => order.lines.map((line) => [line.Item, order.Number])));
  const lastSupplier = new Map([...bought].reverse().filter((line) => !line.ReturnOf).map((line) => [line.Item, line.Supplier]));
  return { rows: list.rows.map((row) => ({ ...row, id: row.item, draft: waiting.get(row.item) ?? '' })), lists, costs: lastCosts(bought), lastSupplier, waiting, capped: list.capped };
}

export async function readOrders(store, states) {
  const [lists, places] = await Promise.all([Promise.all(states.map((state) => purchaseOrders(store, { state }))), listAll(store, 'location')]);
  const place = byId(places);
  const rows = lists.flatMap((list) => list.rows).map((order) => ({ ...order, place: place.get(order.Location)?.Name ?? '', received: stored(sumOf(order.lines, (line) => dec(line.UnitCost).mul(line.received).round(2))), left: sumOf(order.lines, 'left').toNumber() }));
  return { rows: rows.sort((a, b) => (a.Number < b.Number ? 1 : -1)), capped: lists.some((list) => list.capped) };
}

export async function readOrder(store, id) {
  const entry = await store.get(id);
  if (entry?.type?.toLowerCase() !== 'purchaseorder') return null;
  const [{ rows }, lists, receipts] = await Promise.all([readOrders(store, [entry.state]), readLists(store), readReceipts(store, { Order: id })]);
  const order = rows.find((row) => row.id === id);
  const items = byId(lists.items);
  return { order: { ...order, lines: order.lines.map((line) => ({ ...line, item: items.get(line.Item) })) }, lists, receipts: receipts.rows };
}

/** Deliveries and goods sent back, newest first, with their lines. */
export async function readReceipts(store, where = {}) {
  const [receipts, lines, suppliers, places, orders, items, staff] = await Promise.all([listAll(store, 'receipt', { where }), ...['receiptLine', 'supplier', 'location', 'purchaseOrder', 'item', 'staff'].map((type) => listAll(store, type))]);
  const [supplier, place, order, item, person] = [suppliers, places, orders, items, staff].map(byId);
  const back = new Map([...groupBy(lines.filter((line) => line.ReturnOf), (line) => line.ReturnOf)].map(([id, list]) => [id, sumOf(list, 'Qty').neg()]));
  const own = groupBy(lines, (line) => line.Receipt);
  const rows = receipts.map((receipt) => {
    const list = (own.get(receipt.id) ?? []).reverse().map((line) => {
      const gone = back.get(line.id) ?? ZERO;
      return { ...line, item: item.get(line.Item), name: item.get(line.Item)?.Name ?? '', code: item.get(line.Item)?.Code ?? '', back: gone.toNumber(), canGoBack: dec(line.Qty).sub(gone).toNumber() };
    });
    return {
      ...receipt, supplier: supplier.get(receipt.Supplier), supplierName: supplier.get(receipt.Supplier)?.Name ?? '', place: place.get(receipt.Location)?.Name ?? '', orderNumber: order.get(receipt.Order)?.Number ?? '',
      receivedBy: person.get(receipt.ReceivedBy)?.Name ?? '', lines: list, total: stored(sumOf(list, 'LineTotal')), isReturn: receipt.Kind === 'Return', someBack: list.some((line) => line.back > 0),
    };
  });
  return { rows, capped: [receipts, lines].some((list) => list.capped) };
}

/** Suppliers with what is owed, and what is still to come on open orders at the cost of the order. */
export async function readSuppliers(store, ctx) {
  const [suppliers, orders, owed] = await Promise.all([listAll(store, 'supplier'), readOrders(store, ['Approved']), store.can('read', 'supplierPayment') ? payables(store, {}, ctx) : null]);
  const open = groupBy(orders.rows, (order) => order.Supplier);
  const rows = suppliers.map((supplier) => {
    const mine = open.get(supplier.id) ?? [];
    const bill = owed?.rows.find((row) => row.supplier === supplier.id);
    const [ordered, received] = [sumOf(mine, 'total'), sumOf(mine, 'received')];
    const left = sumOf(mine.flatMap((o) => o.lines), (line) => dec(line.left).mul(line.UnitCost).round(2));
    return { ...supplier, ordered: stored(ordered), received: stored(received), toCome: stored(left), owed: bill?.total ?? 0, late: bill ? stored(dec(bill.total).sub(bill.notDue)) : 0, bills: bill?.bills ?? [] };
  });
  return { rows: rows.sort((a, b) => a.Name.localeCompare(b.Name)), seesMoney: Boolean(owed), capped: Boolean(owed?.capped || orders.capped) };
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

/** Counts, adjustments and what was taken for use on these days, and what names something that is not there: `papers` one row for each time somebody saved, `lines` one row for each item. */
export async function readAdjustments(store, { from, to }) {
  const mayRead = (type) => store.definition(type) && store.can('read', type);
  const [moves, counts, items, places, staff, notes, corrections] = await Promise.all([
    movements(store, { from, to }), between(store, 'stockCount', { from, to }), listAll(store, 'item'), listAll(store, 'location'), listAll(store, 'staff'), store.can('read', 'auditNote') ? listAll(store, 'auditNote') : [],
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
  return { papers, lines, capped: Boolean(moves.capped || counts.capped || corrections.capped) };
}

/** Goods moved from one place to another, newest first. */
export async function readTransfers(store) {
  const [transfers, places, items, staff, moves] = await Promise.all([listAll(store, 'stockTransfer'), listAll(store, 'location'), listAll(store, 'item'), listAll(store, 'staff'), listAll(store, 'stockMove', { where: { Kind: 'TransferIn' } })]);
  const [place, item, person] = [places, items, staff].map(byId);
  const own = groupBy(moves, (move) => move.SourceId);
  const rows = transfers.map((row) => {
    const lines = (own.get(row.id) ?? []).map((move) => ({ id: move.id, item: move.Item, name: item.get(move.Item)?.Name ?? '', unit: item.get(move.Item)?.Unit ?? '', qty: dec(move.StockQty).toNumber(), value: orZero(move.StockValue).toNumber() }));
    return { ...row, from: place.get(row.From)?.Name ?? '', to: place.get(row.To)?.Name ?? '', person: person.get(row.Staff)?.Name ?? '', lines, count: lines.length, value: stored(sumOf(lines, 'value')) };
  });
  return { rows, capped: transfers.capped || moves.capped };
}

const IN_OUT = { Receipt: 'bought', SupplierReturn: 'bought', Sale: 'sold', SaleReturn: 'sold', SaleVoid: 'sold', TransferOut: 'moved', TransferIn: 'moved' };

/** What every item had at the start, what came and went, and what it had at the end of these days, all places together. */
export async function stockMovement(store, { from, to }) {
  const [start, end, moves, items] = await Promise.all([onHand(store, { date: addDays(from, -1) }), onHand(store, { date: to }), movements(store, { from, to }), listAll(store, 'item')]);
  const [first, last, inside] = [groupBy(start, (row) => row.item.id), groupBy(end, (row) => row.item.id), groupBy(moves, (move) => move.item)];
  const never = items.filter((item) => item.TrackStock && !item.Inactive && !last.has(item.id)).map((item) => ({ item, levels: [] }));
  const rows = [...[...last.values()].map((levels) => ({ item: levels[0].item, levels })), ...never].map(({ item, levels }) => {
    const { id } = item;
    const mine = inside.get(id) ?? [];
    const part = (kind) => sumOf(mine.filter((move) => (IN_OUT[move.kind] ?? 'other') === kind), 'qty').toNumber();
    return {
      id, code: item.Code, name: item.Name, unit: item.Unit, start: sumOf(first.get(id) ?? [], 'qty').toNumber(), bought: part('bought'), sold: dec(part('sold')).neg().toNumber(), other: dec(part('other')).add(part('moved')).toNumber(),
      end: sumOf(levels, 'qty').toNumber(), value: stored(sumOf(levels, 'value')), moves: mine.length,
    };
  });
  return { rows: rows.sort((a, b) => a.name.localeCompare(b.name)), moved: rows.filter((row) => row.moves > 0).length, capped: Boolean(start.capped || end.capped || moves.capped || items.capped) };
}

/**
 * Delivered goods that have an expiry date, the soonest first, less what of that line went back to the supplier. Nothing tells which pieces were sold, so
 * `onHand` is what is left of the item in that place, of every delivery together.
 */
export async function readExpiry(store, today) {
  const [lines, receipts, suppliers, items, places, stock] = await Promise.all([...['receiptLine', 'receipt', 'supplier', 'item', 'location'].map((type) => listAll(store, type)), onHand(store)]);
  const [receipt, supplier, item, place] = [receipts, suppliers, items, places].map(byId);
  const back = groupBy(lines.filter((line) => line.ReturnOf), (line) => line.ReturnOf);
  const left = new Map(stock.map((row) => [`${row.item.id}|${row.location.id}`, row.qty]));
  const rows = lines.filter((line) => line.ExpiresOn && !line.ReturnOf).map((line) => {
    const of = item.get(line.Item);
    return {
      id: line.id, receipt: line.Receipt, item: line.Item, expires: line.ExpiresOn, days: daysBetween(today, line.ExpiresOn), lot: line.Lot ?? '', name: of?.Name ?? '', code: of?.Code ?? '', unit: line.Unit,
      qty: dec(line.Qty).add(sumOf(back.get(line.id) ?? [], 'Qty')).toNumber(), smallest: of?.Unit ?? '', onHand: (left.get(`${line.Item}|${line.Location}`) ?? ZERO).toNumber(), place: place.get(line.Location)?.Name ?? '',
      supplier: supplier.get(line.Supplier)?.Name ?? '', number: receipt.get(line.Receipt)?.Number ?? '', delivered: line.BusinessDate,
    };
  }).filter((row) => row.qty > 0);
  return { rows: rows.sort((a, b) => a.days - b.days || a.name.localeCompare(b.name)), capped: Boolean(lines.capped || stock.capped) };
}
