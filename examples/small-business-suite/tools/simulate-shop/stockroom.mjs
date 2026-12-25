// Goods that are bought, moved, counted, lost and opened, and the money that goes to suppliers.
import { comingOf } from './expected.mjs';
import { CLERK, OWNER } from './shop.mjs';
import { cents, nextPart, partOf, pesos, sum, units } from './numbers.mjs';

const REFERENCED = new Set(['EWallet', 'BankTransfer']);
const boughtItems = (shop) => [...shop.record.items.values()].filter((item) => item.tracked);
const made = (steps, type) => steps.filter((step) => step.op === 'create' && step.contentType === type);

/** The day of an entry: today, or an earlier day of a month that is still open. */
const dayFor = (shop) => (shop.chance.is(0.06) ? shop.earlierDay() : shop.today);

/** Runs a stock command dated on `day`. */
async function actOn(shop, day, name, input, plan = {}) {
  const ctxOf = shop.ctxOf;
  if (day !== shop.today) shop.ctxOf = (...args) => ({ ...ctxOf.apply(shop, args), businessDate: day });
  try {
    return await shop.act(name, input, { user: OWNER, ...plan });
  } finally {
    if (day !== shop.today) delete shop.ctxOf;
  }
}

export async function openWithStock(shop) {
  const { record, ids, chance } = shop;
  const lines = boughtItems(shop).map((item) => ({ item, qty: Math.max(1, Math.round((item.reorderAt / 1000) * 2.5)) * 1000, cost: item.cost }));
  for (const [place, share_] of [[ids.store, 1], [ids.back, 0.6]]) {
    const some = lines.filter(({ item }) => place === ids.store || (!item.isPack && chance.is(0.6)));
    for (let i = 0; i < some.length; i += 25) {
      const chosen = some.slice(i, i + 25).map((line) => ({ ...line, qty: Math.max(1, Math.round((line.qty / 1000) * share_)) * 1000 }));
      if (!await shop.act('enterOpeningStock', { location: place, lines: chosen.map(({ item, qty, cost }) => ({ item: item.id, qty: units(qty), unitCost: cost / 10000 })) })) continue;
      for (const { item, qty, cost } of chosen) {
        const value = record.come(item.id, place, qty, partOf(qty, cost, 100000), { date: shop.today, kind: 'Opening' });
        record.moved(shop.today, 'Opening', value);
      }
    }
  }
  for (const { pack, piece, factor } of shop.packs) {
    const known = await shop.act('addPack', { item: pack, holds: piece, factor });
    if (known) shop.packs.find((one) => one.pack === pack).id = known.result.id;
  }
}

// --- Buying

/** What is low is ordered from its supplier, some of it by the box. */
export async function orderGoods(shop) {
  const { record, chance, ids } = shop;
  const coming = comingOf(record);
  const low = boughtItems(shop).filter((item) => record.onHand(item.id, ids.store) + (coming.get(item.id) ?? 0) < item.reorderAt);
  for (const [supplier, items] of Map.groupBy(low, (item) => item.supplier)) {
    for (let i = 0; i < items.length; i += 15) await orderFrom(shop, ids[`supplier ${supplier}`], items.slice(i, i + 15), chance);
  }
}

async function orderFrom(shop, supplier, items, chance) {
  const { record } = shop;
  const lines = items.map((item) => {
    const unit = item.units.length > 0 && chance.is(0.5) ? item.units[0] : null;
    const factor = unit?.factor ?? 1;
    return { item: item.id, unit: unit?.id, factor, qty: Math.max(1, Math.round((item.reorderAt * 3) / 1000 / factor)) * 1000, cost: item.cost * factor, received: 0 };
  });
  const isApproved = chance.is(0.8);
  const result = await shop.act('createOrder', {
    supplier, location: shop.ids.store, orderedBy: shop.staff(CLERK), ...(isApproved && { approvedBy: shop.staff(OWNER) }), lines: lines.map((line) => ({ item: line.item, unit: line.unit, qty: units(line.qty), ...(chance.is(0.5) && { unitCost: line.cost / 10000 }) })),
  });
  if (!result) return;
  made(result.steps, 'purchaseLine').forEach((step, i) => { lines[i].id = step.id; });
  const order = { id: result.result.id, supplier, date: shop.today, state: isApproved ? 'Approved' : 'Draft', lines, arrives: shop.offset + chance.from(1, 5) };
  shop.same('order: total', sum(lines, (line) => partOf(line.qty, line.cost, 100000)), cents(result.result.total));
  record.orders.set(order.id, order);
}

/** Orders that wait for somebody: approved, given up, closed, or received in one or more parts. */
export async function goOnWithOrders(shop) {
  const { record, chance } = shop;
  for (const order of record.orders.values()) {
    if (order.state === 'Draft') {
      if (chance.is(0.8)) {
        if (await shop.act('approveOrder', { order: order.id, approvedBy: shop.staff(OWNER) })) order.state = 'Approved';
      } else if (await shop.act('cancelOrder', { order: order.id, reason: 'Not needed' })) order.state = 'Cancelled';
    } else if (order.state === 'Approved' && order.arrives <= shop.offset) await receiveOrder(shop, order);
  }
}

async function receiveOrder(shop, order) {
  const { chance } = shop;
  const waiting = order.lines.filter((line) => line.received < line.qty);
  const came = waiting.some((line) => line.received > 0);
  if (came && chance.is(0.12)) {
    if (await shop.act('closeOrder', { order: order.id, reason: 'The rest will not come' })) order.state = 'Closed';
    return;
  }
  const isPart = chance.is(0.4);
  const lines = waiting.filter(() => !isPart || chance.is(0.7)).map((line) => {
    const left = line.qty - line.received;
    return { from: line, item: line.item, unit: line.unit, factor: line.factor, qty: isPart && left > 1000 ? chance.from(1, left / 1000) * 1000 : left };
  });
  if (lines.length === 0) return;
  const receipt = await receive(shop, { order, supplier: order.supplier, lines });
  if (!receipt) return;
  for (const line of lines) line.from.received += line.qty;
  order.arrives = shop.offset + chance.from(1, 6);
  if (order.lines.every((line) => line.received >= line.qty)) order.state = 'Closed';
}

/** Goods from a supplier that nobody ordered on paper. */
export async function buyDirectly(shop) {
  const { chance, record } = shop;
  const supplier = chance.from(0, 4);
  const items = chance.some(boughtItems(shop).filter((item) => item.supplier === supplier), chance.from(1, 4));
  if (items.length === 0) return;
  const lines = items.map((item) => ({ item: item.id, unit: item.units[0]?.id, factor: item.units[0]?.factor ?? 1, qty: chance.from(1, 6) * 1000 }));
  await receive(shop, { supplier: shop.ids[`supplier ${supplier}`], lines, place: chance.is(0.3) ? shop.ids.back : shop.ids.store, record });
}

/** Works out a delivered line as it is on the supplier's paper. Its VAT is claimed back only when both sides are registered and the goods are taxed. */
function billedLine({ qty, cost, off, factor }, rate, includesVat) {
  const billed = partOf(qty, cost, 100000) - off;
  const vat = partOf(billed, rate, includesVat ? 10000 + rate : 10000);
  return { qty, factor, vat, total: includesVat ? billed : billed + vat };
}

async function receive(shop, { order, supplier, lines, place = shop.ids.store }) {
  const { record, chance } = shop;
  const day = dayFor(shop);
  const from = record.suppliers.get(supplier);
  const isRegistered = record.tax(day).vat > 0;
  const includesVat = !(isRegistered && from.chargesVat && chance.is(0.25));
  const billed = lines.map((line) => {
    const item = record.items.get(line.item);
    const isFree = chance.is(0.02);
    const cost = isFree ? 0 : Math.round((item.cost * line.factor * chance.from(92, 109)) / 10000) * 100 + (chance.is(0.1) ? chance.from(1, 99) : 0);
    const off = !isFree && chance.is(0.08) ? partOf(partOf(line.qty, cost, 100000), chance.from(1, 10), 100) : 0;
    return { ...line, isFree, cost, off };
  });
  const termsDays = chance.is(0.1) ? chance.from(0, 60) : undefined;
  const result = await actOn(shop, day, 'receiveDelivery', {
    order: order?.id, supplier, location: place, supplierInvoice: `INV-${chance.from(100, 9999)}-${shop.commandsRun}`, includesVat, termsDays, receivedBy: shop.staff(CLERK),
    lines: billed.map((line) => ({ ...(line.from ? { orderLine: line.from.id } : { item: line.item, unit: line.unit }), qty: units(line.qty), unitCost: line.cost / 10000, ...(line.off && { amountOff: pesos(line.off) }), ...(line.isFree && { free: true }) })),
  });
  if (!result) return null;
  const ids = made(result.steps, 'receiptLine').map((step) => step.id);
  const saved = await shop.entry(result.result.id);
  const receipt = {
    id: result.result.id, kind: 'Receipt', supplier, date: day, number: saved.Number, due: saved.DueDate, order: order?.id, place, lines: billed.map((line, i) => {
      const rate = isRegistered && from.chargesVat && record.items.get(line.item).vat === 'Vatable' ? record.tax(day).vat : 0;
      const own = billedLine(line, rate, includesVat);
      const stock = record.come(line.item, place, line.qty * line.factor, own.total - own.vat, { date: day, kind: 'Receipt' });
      return { ...own, id: ids[i], item: line.item, stock, back: 0 };
    }),
  };
  record.addReceipt(receipt);
  shop.same('delivery: due', dueOf(day, termsDays ?? from.terms), saved.DueDate);
  shop.same('delivery: total', receipt.total, cents(result.result.total));
  await checkReceipt(shop, receipt);
  return receipt;
}

const dueOf = (day, days) => new Date(Date.parse(`${day}T00:00:00Z`) + days * 86400000).toISOString().slice(0, 10);

async function checkReceipt(shop, receipt) {
  for (const line of receipt.lines) {
    const kept = await shop.entry(line.id);
    shop.same(`${receipt.kind}: line of a delivery`, [line.total, line.vat, line.stock], [cents(kept.LineTotal), cents(kept.InputVat), cents(kept.StockValue) + cents(kept.CostFix)], { line, date: receipt.date });
  }
}

/** Goods go back at what the supplier billed. They leave the shelf at what they are worth on average. */
export async function sendBack(shop) {
  const { record, chance } = shop;
  const receipt = chance.one([...record.receipts.values()].filter((one) => one.kind === 'Receipt' && one.date <= shop.today));
  const line = receipt && chance.one(receipt.lines.filter((one) => one.back < one.qty && one.total > 0));
  if (!line) return;
  const qty = Math.min(line.qty - line.back, chance.from(1, 5) * 1000);
  if (record.onHand(line.item, receipt.place) < qty * line.factor) return;
  const result = await shop.act('returnToSupplier', { receipt: receipt.id, reason: 'Broken on arrival', lines: [{ line: line.id, qty: units(qty) }] });
  if (!result) return;
  const [total, vat] = [nextPart(line.total, line.qty, line.back, qty), nextPart(line.vat, line.qty, line.back, qty)];
  const stock = 0 - record.leave(line.item, receipt.place, qty * line.factor, { date: shop.today, kind: 'SupplierReturn' });
  line.back += qty;
  const id = made(result.steps, 'receiptLine')[0].id;
  const back = { id: result.result.id, kind: 'Return', supplier: receipt.supplier, date: shop.today, number: (await shop.entry(result.result.id)).Number, place: receipt.place, lines: [{ id, item: line.item, qty: 0 - qty, factor: line.factor, total: 0 - total, vat: 0 - vat, stock }] };
  record.addReceipt(back);
  shop.same('goods sent back: total', total, cents(result.result.total));
  await checkReceipt(shop, back);
}

// --- Paying

export async function paySupplier(shop, shift) {
  const { record, chance } = shop;
  const supplier = chance.one([...record.suppliers.keys()].filter((id) => record.owedTo(id) > 0));
  if (!supplier) return;
  const { bills } = record.billsAt(supplier);
  const bill = chance.is(0.4) ? chance.one(bills.filter((one) => one.left > 0)) : null;
  const owed = bill ? bill.left : record.owedTo(supplier);
  const isAhead = !bill && chance.is(0.05);
  const amount = isAhead ? owed + chance.from(100, 50000) : chance.is(0.5) ? owed : chance.from(1, owed);
  const isFromDrawer = Boolean(shift) && !isAhead && amount < 80000 && chance.is(0.6);
  const means = isFromDrawer ? 'Cash' : chance.weighted([['Cheque', 45], ['BankTransfer', 30], ['Cash', 15], ['EWallet', 10]]);
  const input = {
    supplier, method: shop.ids[means], amount: pesos(amount), receipt: bill?.receipt.id, ...(isAhead && { advance: true }), ...(isFromDrawer && { fromDrawer: true }), ...(REFERENCED.has(means) && { reference: `PAY${chance.from(1000, 9999)}` }), ...(means === 'Cheque' && { chequeNumber: String(chance.from(1000, 9999)) }),
  };
  if (chance.is(0.15)) await shop.mistake('more than what is owed to a supplier', 'paySupplier', { ...input, amount: pesos(owed + 1), advance: undefined }, /is owed/, { shift: shift?.id });
  const result = await shop.act('paySupplier', input, { shift: isFromDrawer ? shift.id : null });
  if (!result) return;
  shop.same('supplier payment: balance', owed - amount, cents(result.result.balance), { input });
  const pay = { id: result.result.id, supplier, means, amount, receipt: bill?.receipt.id, date: isFromDrawer ? shift.date : shop.today, shift: isFromDrawer ? shift.id : null };
  record.addSupplierPay(pay);
  if (chance.is(0.08) && await shop.act('voidSupplierPayment', { payment: pay.id, reason: 'Wrong supplier' }, { shift: pay.shift })) record.voidSupplierPay(pay);
}

// --- Moving

const PLACES = (shop) => [shop.ids.store, shop.ids.back];
const inStock = (shop, place, least = 2000) => [...shop.record.levels.values()].filter((level) => level.place === place && level.qty >= least);

export async function transfer(shop) {
  const { record, chance, ids } = shop;
  const [from, to] = chance.is(0.8) ? [ids.back, ids.store] : [ids.store, ids.back];
  const lines = chance.some(inStock(shop, from), chance.from(1, 5)).map((level) => ({ item: level.item, qty: chance.from(1, Math.floor(level.qty / 1000)) * 1000 }));
  if (lines.length === 0 || !await shop.act('transferStock', { from, to, staff: shop.staff(CLERK), lines: lines.map(({ item, qty }) => ({ item, qty: units(qty) })) })) return;
  for (const { item, qty } of lines) carry(record, shop.today, ['TransferOut', 'TransferIn'], [item, from, qty], [item, to, qty]);
}

function carry(record, day, [out, into], [item, place, qty], [item2, place2, qty2]) {
  const worth = record.leave(item, place, qty, { date: day, kind: out });
  record.moved(day, out, 0 - worth);
  record.moved(day, into, record.come(item2, place2, qty2, worth, { date: day, kind: into }));
}

export async function openPack(shop) {
  const { record, chance, ids } = shop;
  const one = chance.one(shop.packs.filter(({ id, pack }) => id && record.onHand(pack, ids.store) >= 1000));
  if (!one) return;
  const packs = chance.from(1, Math.min(3, Math.floor(record.onHand(one.pack, ids.store) / 1000)));
  if (!await shop.act('openPack', { pack: one.id, packs, location: ids.store })) return;
  carry(record, shop.today, ['ConvertOut', 'ConvertIn'], [one.pack, ids.store, packs * 1000], [one.piece, ids.store, packs * one.factor * 1000]);
}

/** Broken, lost, found and used goods. Those that come in cost what they are worth on average, or what the item says when nothing is known. */
export async function adjust(shop) {
  const { record, chance } = shop;
  const place = chance.one(PLACES(shop));
  const reason = chance.weighted([['Damaged', 4], ['Expired', 3], ['Lost', 2], ['OwnUse', 2], ['Found', 2], ['Correction', 2]]);
  const lines = chance.some(inStock(shop, place), chance.from(1, 3)).map((level) => {
    const size = chance.from(1, Math.min(3, Math.floor(level.qty / 1000))) * 1000;
    return { item: level.item, qty: reason === 'Found' || (reason === 'Correction' && chance.is(0.5)) ? size : 0 - size };
  });
  const day = dayFor(shop);
  if (lines.length === 0 || !await actOn(shop, day, 'adjustStock', { location: place, reason, lines: lines.map(({ item, qty }) => ({ item, qty: units(qty) })) })) return;
  for (const { item, qty } of lines) change(shop, day, 'Adjust', item, place, qty, reason);
}

function change(shop, day, kind, item, place, qty, reason) {
  const { record } = shop;
  if (qty < 0) record.moved(day, kind, 0 - record.leave(item, place, 0 - qty, { date: day, kind, reason }), reason);
  else if (qty > 0) {
    const { average } = record.level(item, place);
    const worth = partOf(qty, average || record.items.get(item).cost, 100000);
    const value = record.come(item, place, qty, worth, { date: day, kind, reason });
    record.movedIn(day, kind, value, value - worth, reason);
  }
}

export async function useGoods(shop) {
  const { record, chance, ids } = shop;
  const [level] = chance.some(inStock(shop, ids.store, 5000), 1);
  if (!level) return;
  const qty = chance.from(2, 5) * 1000;
  const taken = await shop.act('issueStock', { location: ids.store, note: 'For the shop', lines: [{ item: level.item, qty: units(qty) }] });
  if (!taken) return;
  const worth = record.leave(level.item, ids.store, qty, { date: shop.today, kind: 'Issue' });
  record.moved(shop.today, 'Issue', 0 - worth);
  if (!chance.is(0.5)) return;
  const back = chance.from(1, qty / 1000 - 1) * 1000;
  if (!await shop.act('returnIssued', { move: made(taken.steps, 'stockMove')[0].id, qty: units(back) })) return;
  const value = record.come(level.item, ids.store, back, nextPart(worth, qty, 0, back), { date: shop.today, kind: 'IssueBack' });
  record.movedIn(shop.today, 'IssueBack', value, value - nextPart(worth, qty, 0, back));
}

/** Somebody counts the shelves. Goods sold between the count and the posting are no difference. */
export async function count(shop, sellMeanwhile) {
  const { record, chance } = shop;
  const place = chance.is(0.75) ? shop.ids.store : shop.ids.back;
  const levels = chance.some([...record.levels.values()].filter((level) => level.place === place), chance.from(4, 25));
  const lines = levels.map((level) => ({ item: level.item, expected: level.qty, counted: Math.max(0, level.qty + (chance.is(0.4) ? chance.from(-3, 2) * 1000 : 0)) }));
  if (lines.length === 0) return;
  const paper = await shop.act('recordCount', { location: place, countedBy: shop.staff(CLERK), lines: lines.map(({ item, counted }) => ({ item, counted: units(counted) })) });
  if (!paper) return;
  shop.same('count: differences', lines.filter((line) => line.expected !== line.counted).length, paper.result.differences);
  if (place === shop.ids.store) await sellMeanwhile();
  const off = lines.filter((line) => line.counted !== line.expected).sort((a, b) => (a.item < b.item ? -1 : 1));
  for (let left = 1; left > 0;) {
    const posted = await shop.act('postCount', { count: paper.result.id });
    if (!posted) return;
    left = posted.result.left;
    for (const line of off.splice(0, posted.result.posted)) change(shop, shop.today, 'Count', line.item, place, line.counted - line.expected);
  }
  shop.same('count: all is posted', 0, off.length);
}

export async function changePrices(shop) {
  const { record, chance } = shop;
  for (const item of chance.some([...record.items.values()], chance.from(1, 4))) {
    const unit = item.units.length > 0 && chance.is(0.3) ? item.units[0] : null;
    const price = Math.max(100, partOf((unit ?? item).price, chance.from(93, 111), 100));
    const cost = !unit && chance.is(0.5) ? Math.max(100, partOf(item.cost, chance.from(9500, 10800), 1000000) * 100) : null;
    if (!await shop.act('setPrice', { item: item.id, unit: unit?.id, ...(cost !== null && { cost: cost / 10000 }), price: pesos(price), staff: shop.staff(OWNER), reason: 'New price list' })) continue;
    (unit ?? item).price = price;
    if (cost !== null) item.cost = cost;
  }
}

export async function addItem(shop) {
  const { record, chance, ids } = shop;
  const code = `N-${record.items.size + 1}`;
  const [price, cost, qty] = [chance.from(1000, 20000), chance.from(500, 900) * 100, chance.is(0.7) ? chance.from(3, 40) * 1000 : 0];
  const input = { code, name: `New ${code}`, category: ids['category Snacks'], unit: 'pack', price: pesos(price), cost: cost / 10000, ...(qty > 0 && { opening: { location: ids.store, qty: units(qty) } }) };
  const result = await shop.act('addItem', input);
  if (!result) return;
  const item = { id: result.result.id, code, name: input.name, category: input.category, unit: 'pack', price, cost, vat: 'Vatable', tracked: true, units: [], supplier: chance.from(0, 4), categoryName: 'Snacks', reorderAt: null };
  record.items.set(item.id, item);
  shop.goods = null;
  if (qty > 0) record.moved(shop.today, 'Opening', record.come(item.id, ids.store, qty, partOf(qty, cost, 100000), { date: shop.today, kind: 'Opening' }));
}
