// What was done that costs money, read from the entries themselves. A note says it in better words, but only a command of the screens writes one:
// an entry of an earlier edition or of another program has none. Every row knows with `isNote` which note already tells the same.
import { dayOf, dec, isBlank, orZero, peso, sumOf } from '../hotel/commands/common.mjs';
import { nameFrom } from '../inventory/commands/common.mjs';
import { showDate } from '../../shell/dates.mjs';
import { about, discountText, hasDiscount, hotel, isBelow, isLaw, money, never, saleOf, takenOff, uniq } from './activity-hotel.mjs';
import { count, group, numbered } from './activity-reading.mjs';

const lastChange = (row) => ({ at: row.updatedAt, date: dayOf(row.updatedAt), by: row.by, byName: row.byName });
const amountAndNumber = (row) => [peso(row.Amount), row.Number].filter(Boolean).join(', ');

// Till.

const GO_ON = ['Finished as a new sale.', 'Put aside as a layaway.'];

async function till(read) {
  const [sales, dropped, lines] = await Promise.all([read.days('sale', 'BusinessDate'), read.changed('sale', 'Cancelled', 'EndReason'), read.days('saleLine', 'BusinessDate')]);
  const heads = await read.byId('sale', [...lines.map((line) => line.Sale), ...sales.map((sale) => sale.ReturnOf)], sales);
  return [
    ...dropped.filter((sale) => !GO_ON.includes(sale.EndReason)).map((sale) => ({
      ...lastChange(sale), id: `dropped-${sale.id}`, action: sale.Kind === 'Layaway' ? 'Layaway cancelled' : 'Held sale dropped', ...saleOf(sale), detail: isBlank(sale.Basket?.total) ? '' : peso(sale.Basket.total),
      reason: sale.EndReason, isNote: about(sale.id, 'Held sale dropped', 'Layaway cancelled'),
    })),
    ...sales.filter((sale) => sale.state === 'Voided').map((sale) => ({
      id: `void-${sale.id}`, at: sale.VoidedAt, date: sale.BusinessDate, by: sale.by, byName: sale.byName, action: 'Sale voided', ...saleOf(sale), amount: sale.Total, detail: peso(sale.Total), reason: sale.VoidReason, approvedBy: sale.VoidedBy,
      isNote: about(sale.id, 'Sale voided'),
    })),
    ...sales.filter((sale) => sale.Kind === 'Return' && sale.state === 'Completed').map((sale) => ({
      id: `return-${sale.id}`, at: sale.CompletedAt, date: sale.BusinessDate, by: sale.EnteredBy ?? sale.madeBy, action: 'Goods taken back', ...saleOf(sale), amount: dec(sale.Total).abs(),
      detail: `${peso(dec(sale.Total).abs())}, from sale ${heads.get(sale.ReturnOf)?.Number ?? ''}`.trim(), reason: sale.Reason, approvedBy: sale.ApprovedBy, approvals: [sale.Approval], isNote: about(sale.id, 'Goods taken back'),
    })),
    ...cheaper(lines.filter((line) => !line.ReturnOf && !isBelow(line.Qty)), heads),
  ];
}

function cheaper(lines, heads) {
  const row = (own) => {
    const sale = heads.get(own[0].Sale);
    return {
      at: sale?.CompletedAt ?? own[0].createdAt, date: own[0].BusinessDate, by: sale?.EnteredBy ?? sale?.madeBy, ...saleOf(sale), reason: own.find((line) => line.PriceReason)?.PriceReason,
      approvedBy: own.find((line) => line.ApprovedBy)?.ApprovedBy, approvals: own.map((line) => line.Approval),
    };
  };
  const [given, changed] = ['Discount given at the till', 'Price changed at the till'];
  const cut = lines.filter((line) => !isBlank(line.ListPrice) && dec(line.UnitPrice).cmp(line.ListPrice) < 0);
  return [
    ...group(lines.filter(hasDiscount), (line) => `${line.Sale}|${line.DiscountKind}`).map((own) => ({
      ...row(own), id: `cut-${own[0].id}`, action: given, amount: takenOff(own), detail: discountText(own), isNote: isLaw(own[0].DiscountKind) ? never : about(own[0].Sale, given),
    })),
    ...group(cut, (line) => line.Sale).map((own) => ({
      ...row(own), id: `price-${own[0].id}`, action: changed, detail: own.map((line) => `${line.Description}: ${peso(line.UnitPrice)} in place of ${peso(line.ListPrice)}`).join('; '), isNote: about(own[0].Sale, changed),
    })),
  ];
}

// Stock.

const WHY = { OwnUse: 'Own use' };

async function stock(read) {
  const [moves, received, returned, prices, paid, voids] = await Promise.all([
    read.days('stockMove', 'BusinessDate'), read.days('receiptLine', 'BusinessDate'), read.list('receipt', { where: { Kind: 'Return', BusinessDate: read.span } }), read.days('itemPrice', 'BusinessDate'), read.days('supplierPayment', 'BusinessDate'), read.changed('supplierPayment', 'Voided', 'VoidReason'),
  ]);
  const over = received.filter((line) => !isBlank(line.OverReason));
  const [items, counts, suppliers, units] = await Promise.all([
    read.byId('item', [...moves, ...over, ...prices].map((row) => row.Item)), read.byId('stockCount', moves.filter((move) => move.Kind === 'Count').map((move) => move.SourceId)),
    read.byId('supplier', [...over, ...returned, ...paid, ...voids].map((row) => row.Supplier)), read.byId('itemUnit', prices.map((row) => row.Unit)),
  ]);
  const supplierOf = (row) => nameFrom(suppliers, row.Supplier);
  return [
    ...movedStock(moves, items, counts),
    ...over.map((line) => ({
      id: `over-${line.id}`, at: line.createdAt, date: line.BusinessDate, by: line.madeBy, action: 'More received than ordered', subject: items.get(line.Item)?.Name, detail: [supplierOf(line), peso(line.LineTotal)].join(', '),
      reason: line.OverReason, isNote: never,
    })),
    ...returned.map((row) => ({
      id: `sent-back-${row.id}`, at: row.createdAt, date: row.BusinessDate, by: row.madeBy, staff: row.ReceivedBy, action: 'Goods sent back to a supplier', subject: supplierOf(row), detail: [peso(sumOf(received.filter((line) => line.Receipt === row.id), 'LineTotal').abs()), row.Number].filter(Boolean).join(', '), reason: row.Note, isNote: never,
    })),
    ...prices.filter((row) => !isBlank(row.PriceBefore) && !dec(row.PriceBefore).eq(row.Price)).map((row) => ({
      id: `new-price-${row.id}`, at: row.At, date: row.BusinessDate, by: row.madeBy, staff: row.Staff, action: 'Price changed', subject: [items.get(row.Item)?.Name, units.get(row.Unit)?.Name].filter(Boolean).join(', '),
      detail: `From ${peso(row.PriceBefore)} to ${peso(row.Price)}`, reason: row.Reason, isNote: never,
    })),
    ...paid.map((row) => ({ id: `supplier-${row.id}`, at: row.PaidAt, date: row.BusinessDate, by: row.EnteredBy ?? row.madeBy, action: 'Supplier paid', subject: supplierOf(row), detail: amountAndNumber(row), reason: row.Note, isNote: never })),
    ...voids.map((row) => ({ ...lastChange(row), id: `supplier-void-${row.id}`, action: 'Payment to a supplier voided', subject: supplierOf(row), detail: amountAndNumber(row), reason: row.VoidReason, isNote: never })),
  ];
}

/** One row for what was saved together. */
function movedStock(moves, items, counts) {
  const together = (move) => [move.At, move.Location, move.Reason, move.Note, move.EnteredBy].join('|');
  const rows = (kind, keyOf, more) => group(moves.filter((move) => move.Kind === kind), keyOf).map((own) => {
    const value = `${count(own.length, 'item')}, value ${peso(sumOf(own, 'StockValue'))}`;
    return {
      id: `stock-${own[0].id}`, at: own[0].At, date: own[0].BusinessDate, by: own[0].EnteredBy, approvals: own.map((move) => move.Approval), subject: numbered(uniq(own.map((move) => items.get(move.Item)?.Name))),
      detail: value, reason: own[0].Note, isNote: never, ...more(own, value),
    };
  });
  return [
    ...rows('Adjust', together, (own, value) => ({
      action: 'Stock adjusted', detail: [WHY[own[0].Reason] ?? own[0].Reason, value].filter(Boolean).join(': '), isNote: (note) => note.Action === 'Stock adjusted' && own.some((move) => move.id === note.SubjectId),
    })),
    ...rows('Count', (move) => move.SourceId, ([{ SourceId }]) => ({ action: 'Count posted', subject: `Count ${counts.get(SourceId)?.Number ?? ''}`.trim(), isNote: about(SourceId, 'Count posted') })),
    ...rows('Issue', together, () => ({ action: 'Stock taken for use' })),
  ];
}

// Books.

async function books(read) {
  const [vouchers, voidVouchers, voidDeposits, journals, reopened] = await Promise.all([
    read.days('cashVoucher', 'BusinessDate'), read.changed('cashVoucher', 'Voided', 'VoidReason'), read.changed('bankDeposit', 'Voided', 'VoidReason'), read.written('journal', { Origin: 'Manual' }), read.changed('periodClose', 'Reopened'),
  ]);
  return [
    ...vouchers.map((row) => ({
      id: `voucher-${row.id}`, at: row.createdAt, date: row.BusinessDate, by: row.EnteredBy ?? row.madeBy, action: 'Money paid out', subject: [row.Number, row.Payee].filter(Boolean).join(', '), detail: `${peso(row.Amount)} for ${row.Purpose}`,
      approvedBy: row.ApprovedBy, approvals: [row.Approval], isNote: never,
    })),
    ...voidVouchers.map((row) => ({ ...lastChange(row), id: `voucher-void-${row.id}`, action: 'Voucher voided', subject: [row.Number, row.Payee].filter(Boolean).join(', '), detail: peso(row.Amount), reason: row.VoidReason, isNote: never })),
    ...voidDeposits.map((row) => ({ ...lastChange(row), id: `deposit-void-${row.id}`, action: 'Bank deposit voided', subject: row.Number, detail: peso(row.Amount), reason: row.VoidReason, isNote: never })),
    ...journals.map((row) => ({
      id: `journal-${row.id}`, at: row.createdAt, date: dayOf(row.createdAt), by: row.EnteredBy ?? row.madeBy, action: row.Reverses ? 'Journal entry reversed' : 'Journal entry by hand', subject: row.Number, place: ['books-journal', { id: row.id }],
      detail: `${row.Description}, ${peso(sumOf(row.Lines, 'Debit'))}, dated ${showDate(row.BusinessDate) || row.BusinessDate}`, approvals: [row.Approval], isNote: never,
    })),
    ...reopened.map((row) => ({ ...lastChange(row), id: `month-${row.id}`, by: row.ReopenedBy ?? row.by, action: 'Month opened again', subject: `Books of ${row.Period}`, detail: '', reason: row.Note, isNote: never })),
  ];
}

// Projects.

async function projects(read) {
  const [costs, entries, lost, rates] = await Promise.all([read.days('projectCost', 'BusinessDate'), read.days('projectEntry', 'BusinessDate'), read.changed('project', 'Lost'), read.written('workerRate')]);
  const [heads, workers, cancelled] = await Promise.all([
    read.byId('project', [...costs, ...entries].map((row) => row.Project)), read.byId('worker', rates.map((row) => row.Worker)), read.byId('projectEntry', entries.map((row) => row.Cancels)),
  ]);
  const of = (row) => ({ at: row.createdAt, date: row.BusinessDate, by: row.EnteredBy ?? row.madeBy ?? row.by, subject: nameFrom(heads, row.Project), place: ['construction-project', { id: row.Project }], isNote: never });
  return [
    ...costs.filter((row) => row.Reverses || row.Shift).map((row) => ({
      ...of(row), id: `cost-${row.id}`, action: row.Reverses ? 'Project cost reversed' : 'Project cost paid from the drawer', detail: [row.Description, row.Party, peso(orZero(row.Paid ?? row.Cost).abs())].filter(Boolean).join(', '),
      approvedBy: row.ApprovedBy, approvals: [row.Approval],
    })),
    ...entries.filter((row) => ['Cancel', 'Return'].includes(row.Kind)).map((row) => ({
      ...of(row), id: `entry-${row.id}`, action: row.Kind === 'Return' ? 'Money given back to a client' : 'Project bill or payment cancelled',
      detail: [cancelled.get(row.Cancels)?.Number, peso(orZero(row.Receivable).abs())].filter(Boolean).join(', '), reason: row.Description,
    })),
    ...lost.map((row) => ({ ...lastChange(row), id: `lost-${row.id}`, action: 'Project given up', subject: row.Name, place: ['construction-project', { id: row.id }], detail: '', reason: row.EndReason, isNote: never })),
    ...rates.map((row) => ({
      id: `rate-${row.id}`, at: row.createdAt, date: dayOf(row.createdAt), by: row.madeBy, action: 'Day rate of a worker set', subject: workers.get(row.Worker)?.Name, detail: `${peso(row.DayRate)} a day from ${showDate(row.EffectiveFrom)}`, isNote: never,
    })),
  ];
}

const percent = (rate) => `${Number(orZero(rate).mul(100).toString())}%`;
/** A business that never was registered for VAT is not shown the word. */
function vatOf(row, all) {
  if (row.VatRegistered) return `VAT ${percent(row.VatRate)}`;
  return all.some((other) => other.VatRegistered && other.EffectiveFrom < row.EffectiveFrom) ? 'Not registered for VAT' : null;
}

async function setup(read) {
  const [all, written] = await Promise.all([read.list('taxSetting'), read.written('taxSetting')]);
  return written.map((row) => ({
    id: `tax-${row.id}`, at: row.createdAt, date: dayOf(row.createdAt), by: row.madeBy, action: 'Tax and discount rates set', subject: `From ${showDate(row.EffectiveFrom)}`,
    detail: [vatOf(row, all), `senior ${percent(row.SeniorRate)}`, `PWD ${percent(row.PwdRate)}`, `service charge ${percent(row.ServiceRate)}`].filter(Boolean).join(', '), isNote: never,
  }));
}

/** `needs` is the entry a business has when it uses the part. */
export const SOURCES = [
  { needs: 'booking', read: hotel }, { needs: 'payment', read: money }, { needs: 'sale', read: till }, { needs: 'stockMove', read: stock }, { needs: 'journal', read: books },
  { needs: 'projectCost', read: projects }, { needs: 'taxSetting', read: setup },
];
