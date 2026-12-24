// Batches for the mini package, accepted and refused, in one order. Replayed on LocalStore and on a real server.

const id = () => crypto.randomUUID();
const make = (contentType, entryId, data, more = {}) => ({ op: 'create', contentType, id: entryId, data, ...more });
const move = (entryId, transition, data) => ({ op: 'transition', id: entryId, transition, ...(data && { data }) });

export function sequence() {
  const items = [];
  const add = (name, steps, more = {}) => items.push({ name, steps, ...more });
  const edit = (name, entryId, data, more = {}) => items.push({ name, update: { id: entryId, data }, ...more });
  const parts = [shapes, masterData, nights, tills, charges, payments, books, tickets, repeats];
  const ids = {};
  for (const part of parts) part({ add, edit, ids });
  return items;
}

function shapes({ add }) {
  const twice = id();
  add('no steps', []);
  add('too many steps', Array.from({ length: 101 }, () => make('account', id(), { Code: id(), Name: 'Many' })));
  add('two entries under one id', [make('account', twice, { Code: 'T1', Name: 'One' }), make('account', twice, { Code: 'T2', Name: 'Two' })]);
  add('a transition of nothing', [move(id(), 'Close')]);
}

function masterData({ add, edit, ids }) {
  Object.assign(ids, { room: id(), other: id(), settings: id() });
  add('settings take their defaults', [make('settings', ids.settings, { Name: 'Sample Inn' })]);
  add('settings hold one entry', [make('settings', id(), { Name: 'Second Inn' })]);
  add('a clerk makes no settings', [make('settings', id(), { Name: 'Third Inn' })], { by: 'Clerk' });
  add('two rooms', [make('room', ids.room, { Code: '101', Rate: 1120.5 }), make('room', ids.other, { Code: '102', Rate: 0, Note: '' })]);
  add('a room code is used once', [make('room', id(), { Code: '103', Rate: 5 }), make('room', id(), { Code: '101', Rate: 5 })]);
  add('a clerk makes no room', [make('room', id(), { Code: '104', Rate: 5 })], { by: 'Clerk' });
  add('an id is used once', [make('room', ids.room, { Code: '105', Rate: 5 })]);
  add('a required field is missing, another is not declared', [make('room', id(), { Colour: 'Red', Rate: 5 })]);
  add('a wrong type', [make('room', id(), { Code: 106, Rate: 'five' })]);
  add('text for an amount', [make('room', id(), { Code: '107', Rate: '5' })]);
  add('too many decimals', [make('room', id(), { Code: '108', Rate: 5.005 })]);
  add('below the least', [make('room', id(), { Code: '109', Rate: -1 })]);
  add('above the most', [make('room', id(), { Code: '110', Rate: 100000.01 })]);
  add('a computed value is sent', [make('room', id(), { Code: '111', Rate: 10, RateWithTax: 11.2 })]);
  edit('a price change is worked out again', ids.room, { Code: '101', Rate: 1500 });
  edit('an edit may carry the computed value it read', ids.room, { Code: '101', Rate: 1500, RateWithTax: 1680, Note: 'Sea side' });
  edit('an edit with a changed computed value', ids.room, { Code: '101', Rate: 1500, RateWithTax: 1 });
  edit('an edit takes the code of another room', ids.other, { Code: '101', Rate: 1 });
  edit('an edit leaves a required field out', ids.other, { Rate: 1 });
  edit('a clerk edits no room', ids.other, { Code: '102', Rate: 1 }, { by: 'Clerk' });
  edit('an edit with no data', ids.other, {});
  edit('an edit of nothing', id(), { Code: '1' });
}

function nights({ add, ids }) {
  const { room, other } = ids;
  const [first, second] = [id(), id()];
  add('a night is held', [make('roomNight', first, { Room: room, Night: '2026-12-24', Guest: 'Ana' }), make('roomNight', id(), { Room: room, Night: '2026-12-25' })]);
  add('the night is taken', [make('roomNight', id(), { Room: other, Night: '2026-12-24' }), make('roomNight', id(), { Room: room, Night: '2026-12-24' })]);
  add('the night in capitals is the same room', [make('roomNight', id(), { Room: room.toUpperCase(), Night: '2026-12-24' })]);
  add('release, then hold for another', [move(first, 'Release'), make('roomNight', second, { Room: room, Night: '2026-12-24', Guest: 'Ben' })]);
  add('the released night cannot come back', [move(first, 'HoldAgain')]);
  add('a released night is not released again', [move(first, 'Release')]);
  add('no such transition', [move(second, 'Burn')]);
  add('a clerk releases no night', [move(second, 'Release')], { by: 'Clerk' });
  add('a night written wrong', [make('roomNight', id(), { Room: room, Night: '24-12-2026' })]);
  add('a night of a room that is not there', [make('roomNight', id(), { Room: '00000000-0000-4000-8000-000000000001', Night: '2026-12-24' })]);
  add('a night of something else', [make('roomNight', id(), { Room: first, Night: '2026-12-24' })]);
  add('a room that is no id', [make('roomNight', id(), { Room: '101', Night: '2026-12-24' })]);
  add('an entry with no lifecycle', [move(room, 'Release')]);
}

function tills({ add, ids }) {
  Object.assign(ids, { shift: id(), closed: id() });
  add('a shift opens with a number', [make('shift', ids.closed, { Drawer: 'Front', OpeningCash: 1000 })], { by: 'Clerk' });
  add('one open shift for a drawer', [make('shift', id(), { Drawer: 'Front', OpeningCash: 1 })]);
  add('a refused shift gives its number back', [make('shift', id(), { Drawer: 'Back', OpeningCash: 1 }), make('shift', id(), { Drawer: 'Front', OpeningCash: 1 })]);
  add('closing needs the count', [move(ids.closed, 'Close')], { by: 'Clerk' });
  add('closing needs the count, not a note', [move(ids.closed, 'Close', { Note: 'Counted twice' })], { by: 'Clerk' });
  add('closing takes only its fields', [move(ids.closed, 'Close', { CountedCash: 1000, Drawer: 'Mine', OpeningCash: 0 })], { by: 'Clerk' });
  add('a difference is explained', [move(ids.closed, 'Close', { CountedCash: 990.5 })], { by: 'Clerk' });
  add('a count is a number', [move(ids.closed, 'Close', { CountedCash: '990', Note: 'Short of coins' })], { by: 'Clerk' });
  add('the shift closes', [move(ids.closed, 'Close', { CountedCash: 990.5, Note: 'Short of coins' })], { by: 'Clerk' });
  add('the drawer opens again, numbered next', [make('shift', ids.shift, { Drawer: 'Front', OpeningCash: 500, Number: 'SH-9999' })]);
}

function charges({ add, ids }) {
  const { shift, closed } = ids;
  Object.assign(ids, { charge: id(), senior: id(), voided: id() });
  add('charges are worked out', [
    make('charge', ids.charge, { Shift: shift, What: 'Room', Qty: 2, Price: 1120, VatRate: 0.12, PaidAt: '2026-12-24T10:00:00Z' }),
    make('charge', ids.senior, { Shift: shift, What: 'Meal', Qty: 1.5, Price: 333.3333, VatRate: 0.12, Discount: 'Senior', DiscountId: 'S-1', Senior: true }),
    make('charge', ids.voided, { Shift: shift, What: 'Soap', Qty: 1, Price: 10 }),
  ]);
  add('a discount needs its id', [make('charge', id(), { Shift: shift, What: 'Meal', Qty: 1, Price: 1, Discount: 'Senior' })]);
  add('a discount of a kind that is not there', [make('charge', id(), { Shift: shift, What: 'Meal', Qty: 1, Price: 1, Discount: 'Friend' })]);
  add('a list where one option goes', [make('charge', id(), { Shift: shift, What: 'Meal', Qty: 1, Price: 1, Discount: ['Staff'] })]);
  add('no charge on a closed shift', [make('charge', id(), { Shift: closed, What: 'Meal', Qty: 1, Price: 1 })]);
  add('no charge without a shift', [make('charge', id(), { What: 'Meal', Qty: 1, Price: 1 })]);
  add('an amend that changes nothing', [move(ids.charge, 'Amend', { Qty: 2 })]);
  add('an amend is worked out again', [move(ids.charge, 'Amend', { Qty: 3.25, Discount: 'Senior', DiscountId: 'S-2', Senior: true })]);
  add('a void says why', [move(ids.voided, 'Void', { VoidReason: '  ' })]);
  add('the owner voids no charge of his own without the setting', [move(ids.voided, 'Void', { VoidReason: 'Wrong item' })]);
  add('a clerk charges', [make('charge', (ids.clerks = id()), { Shift: shift, What: 'Water', Qty: 7, Price: 12.35, VatRate: 0.12 })], { by: 'Clerk' });
  add('the owner voids the charge of the clerk', [move(ids.clerks, 'Void', { VoidReason: 'Wrong item' })]);
  add('a voided charge is not amended', [move(ids.clerks, 'Amend', { Qty: 1 })]);
  add('all or nothing', [make('charge', id(), { Shift: shift, What: 'Meal', Qty: 1, Price: 1 }), move(ids.clerks, 'Void', { VoidReason: 'Again' })]);
}

function payments({ add, edit, ids }) {
  ids.paid = id();
  const pay = (data) => make('payment', id(), { Method: 'Cash', ...data });
  add('a deposit and a payment', [pay({ Kind: 'Deposit', Folio: 'F1', Amount: 1000, Seq: 1 }), make('payment', ids.paid, { Kind: 'Payment', Folio: 'F1', Amount: 500.25, Seq: 2, Method: 'Card' })]);
  add('part of the deposit', [pay({ Kind: 'DepositUse', Folio: 'F1', Amount: 400.1, Seq: 3 })]);
  add('more than is left, counting the step before', [pay({ Kind: 'DepositUse', Folio: 'F1', Amount: 500, Seq: 4 }), pay({ Kind: 'DepositUse', Folio: 'F1', Amount: 100, Seq: 5 })]);
  add('the deposit of another folio', [pay({ Kind: 'DepositUse', Folio: 'F2', Amount: 1 })]);
  add('one place in the bill', [pay({ Kind: 'Payment', Folio: 'F1', Amount: 1, Seq: 2 })]);
  add('no place is no clash', [pay({ Kind: 'Payment', Folio: 'F1', Amount: 1 }), pay({ Kind: 'Payment', Folio: 'F1', Amount: 1 })]);
  add('nothing is no payment', [pay({ Kind: 'Payment', Folio: 'F1', Amount: 0 })]);
  add('a refund of nothing', [pay({ Kind: 'Refund', Folio: 'F1', Amount: 1 })]);
  add('a refund above what was paid', [pay({ Kind: 'Refund', Folio: 'F1', Amount: 500.26, RefundOf: ids.paid })]);
  add('a clerk refunds nothing', [pay({ Kind: 'Refund', Folio: 'F1', Amount: 1, RefundOf: ids.paid })], { by: 'Clerk' });
  add('a refund', [pay({ Kind: 'Refund', Folio: 'F1', Amount: 500.25, RefundOf: ids.paid })]);
  add('a void frees no place in the bill', [move(ids.paid, 'Void', { VoidReason: 'Bounced' }), pay({ Kind: 'Payment', Folio: 'F1', Amount: 1, Seq: 2 })]);
  add('a voided payment frees none either', [move(ids.paid, 'Void', { VoidReason: 'Bounced' })]);
  edit('a payment is not edited', ids.paid, { Kind: 'Payment', Folio: 'F1', Amount: 1, Method: 'Cash' }, { by: 'Clerk' });
}

function books({ add }) {
  const month = id();
  const entry = (key, lines, date = '2026-12-24') => make('journal', id(), { BusinessDate: date, Period: date.slice(0, 7), Key: key, Lines: lines.map(([Account, Debit, Credit]) => ({ Account, Debit, Credit })) });
  add('accounts', [make('account', id(), { Code: '1000', Name: 'Cash' }), make('account', id(), { Code: '4000', Name: 'Sales' }), make('account', id(), { Code: '2100', Name: 'VAT payable' })]);
  add('an entry that balances', [entry('J1', [['1000', 1120.1, 0], ['4000', 0, 1000.09], ['2100', 0, 120.01]])]);
  add('an entry that does not', [entry('J2', [['1000', 1120.1, 0], ['4000', 0, 1000.09], ['2100', 0, 120]])]);
  add('an account that is not there', [entry('J3', [['1000', 1, 0], ['9999', 0, 1]])]);
  add('a line with both sides', [entry('J4', [['1000', 5, 4], ['4000', 0, 1]])]);
  add('one line', [entry('J5', [['1000', 0, 0]])]);
  add('a line with a strange part', [make('journal', id(), { BusinessDate: '2026-12-24', Period: '2026-12', Key: 'J6', Lines: [{ Account: '1000', Debit: -1, Credit: 0, Colour: 'Red' }, { Account: '4000', Debit: -1 }] })]);
  add('lines as text', [make('journal', id(), { BusinessDate: '2026-12-24', Period: '2026-12', Key: 'J7', Lines: 'none' })]);
  add('posted once', [entry('J1', [['1000', 1, 0], ['4000', 0, 1]])]);
  add('the month closes', [make('periodClose', month, { Period: '2026-11' })]);
  add('a closed month takes nothing', [entry('J8', [['1000', 1, 0], ['4000', 0, 1]], '2026-11-30')]);
  add('it opens again', [move(month, 'Reopen'), entry('J8', [['1000', 1, 0], ['4000', 0, 1]], '2026-11-30')]);
  add('and closes again', [make('periodClose', id(), { Period: '2026-11' })]);
}

function tickets({ add, ids }) {
  const { room, other } = ids;
  const [full, clerks] = [id(), id()];
  const ticket = (data) => make('ticket', id(), { Title: 'Lamp', ...data });
  add('a ticket with everything', [make('ticket', full, {
    Title: 'Leaking tap', Code: 'AB-12', Email: 'ana@example.com', Site: 'https://example.com/a?b=c', On: '2026-12-24', At: '2026-12-24T08:30:00+08:00', Hour: '08:30', Count: 3, Done: false,
    Tags: ['Red', 'Blue'], Needs: ['Red'], Rooms: [room, other], Items: [{ Sku: 'A' }, { Sku: 'B' }], Extra: { Any: { Thing: [1, 2] } }, Barcode: ' 480001 ',
  })]);
  add('wrong in many ways', [ticket({ Title: 'Ab', Code: 'ab-12', Email: 'ana', Site: 'ftp://example.com', On: '2019-12-31', At: 'noon', Hour: '25:00', Count: 11, Done: 'perhaps', Tags: 'Red', Needs: ['Red', 'Red'], Rooms: [room, room] })]);
  add('wrong in other ways', [ticket({ Title: 'A'.repeat(41), Code: 'AB-12\n', On: '2026-13-01', Count: 1.5, Tags: ['Pink'], Rooms: room, Items: 'none', Extra: [], Day: 4, Barcode: true })]);
  add('numbers as text', [ticket({ Count: '4', Done: 'true' })]);
  add('empty text and nothing', [ticket({ Code: '', Count: null, Tags: [], Rooms: [], Email: null })]);
  add('an empty email', [ticket({ Email: '' })]);
  add('rooms that are not there', [ticket({ Rooms: ['00000000-0000-4000-8000-000000000001'] })]);
  add('rooms that are tickets', [ticket({ Rooms: [full] })]);
  add('a barcode twice', [ticket({ Barcode: '480001' })]);
  add('an item twice', [ticket({ Items: [{ Sku: 'a' }, { Sku: 'A' }] })]);
  add('too many items', [ticket({ Items: [{ Sku: '1' }, { Sku: '2' }, { Sku: '3' }, { Sku: '4' }] })]);
  add('a tag it needs', [ticket({ Tags: ['Red'], Needs: ['Red', 'Green'] })]);
  add('a field in other letters', [ticket({ title: 'Twice' })]);
  add('five of one name', Array.from({ length: 5 }, () => ticket({ Title: 'Lamp out' })));
  add('a ticket of the clerk', [make('ticket', clerks, { Title: 'Towels', Count: 2 })], { by: 'Clerk' });
  add('a clerk moves only his own', [move(full, 'Start')], { by: 'Clerk' });
  add('the count goes down', [move(clerks, 'Start', { Count: 1 })], { by: 'Clerk' });
  add('the count goes up', [move(clerks, 'Start', { Count: 5, Tags: ['Green'] })], { by: 'Clerk' });
  add('a move that sends nothing', [move(full, 'Start')]);
  add('finished without saying so', [move(clerks, 'Finish')]);
  add('finished', [move(clerks, 'Finish', { Done: true })]);
}

function repeats({ add }) {
  const [key, refused] = [`key-${id()}`, `key-${id()}`];
  const steps = [make('account', id(), { Code: '5000', Name: 'Supplies' })];
  add('posted with a key', steps, { key });
  add('sent again', steps, { key });
  add('the key with other steps', [make('account', id(), { Code: '5001', Name: 'Other' })], { key });
  add('the key of another person', [make('account', id(), { Code: '5002', Name: 'Other' })], { key, by: 'Clerk' });
  add('refused with a key', [make('account', id(), { Code: '5000', Name: 'Again' })], { key: refused });
  add('a refusal frees the key', [make('account', id(), { Code: '5003', Name: 'Fuel' })], { key: refused });
}

// --- Random batches -----------------------------------------------------------------------------

/**
 * Batches of sales, payments, shifts and entries with odd values, the same for the same seed but for their ids.
 * Whoever runs it answers each batch with true when it was stored, so that later ones build on what is there.
 */
export function* randomSequence(seed, count) {
  const random = generator(seed);
  const pick = (list) => list[Math.floor(random() * list.length)];
  const known = { shift: [], charge: [], payment: [], room: [], roomNight: [], ticket: [] };
  let pending = [];
  const amount = (most, places = 2) => Number((random() * most).toFixed(places));
  const anId = (type) => pick(known[type]) ?? id();
  const makers = {
    shift: () => ({ Drawer: `R${pick([1, 2, 3])}`, OpeningCash: amount(2000) }),
    room: () => ({ Code: `R-${Math.floor(random() * 30)}`, Rate: amount(5000) }),
    roomNight: () => ({ Room: anId('room'), Night: `2027-01-0${pick([1, 2, 3, 4])}` }),
    charge: () => ({ Shift: anId('shift'), What: pick(['Room', 'Meal', 'Laundry']), Qty: pick([1, 2, 3, 0.5, 1.125, amount(20, 3)]), Price: pick([amount(3000), amount(50, 4), 0, -amount(100)]), ...(random() < 0.8 && { VatRate: pick([0.12, 0, 0.03]) }), ...(random() < 0.4 && { Discount: pick(['Senior', 'None', 'Staff']), DiscountId: 'S-9', Senior: random() < 0.6 }) }),
    payment: () => ({ Kind: pick(['Payment', 'Deposit', 'DepositUse', 'DepositUse', 'Refund']), Folio: `R${pick([1, 2, 3, 4])}`, Amount: amount(900), Method: 'Cash', ...(random() < 0.3 && { Seq: Math.floor(random() * 40) }), ...(random() < 0.3 && { RefundOf: anId('payment') }) }),
    ticket: () => ({ Title: `Ticket ${Math.floor(random() * 40)}`, ...(random() < 0.5 && { Count: Math.floor(random() * 13) }) }),
  };
  const moves = {
    shift: () => ['Close', { CountedCash: amount(2000), ...(random() < 0.7 && { Note: 'Counted by hand' }) }],
    charge: () => pick([['Amend', { Qty: pick([1, 2, amount(9, 3)]) }], ['Void', { VoidReason: 'Mistake' }]]),
    payment: () => ['Void', { VoidReason: 'Mistake' }],
    roomNight: () => [pick(['Release', 'HoldAgain'])],
    ticket: () => ['Start', { Count: Math.floor(random() * 13) }],
  };
  const step = () => {
    if (random() < 0.35) {
      const type = pick(Object.keys(moves));
      return move(anId(type), ...moves[type]());
    }
    const type = pick(['shift', 'room', 'roomNight', 'charge', 'charge', 'charge', 'payment', 'payment', 'ticket']);
    const made = id();
    pending.push([type, made]);
    return make(type, made, makers[type]());
  };
  for (let index = 0; index < count; index++) {
    pending = [];
    const stored = yield { name: `random ${index}`, by: random() < 0.3 ? 'Clerk' : 'Owner', steps: Array.from({ length: pick([1, 1, 1, 2, 3, 5]) }, step) };
    if (stored) for (const [type, made] of pending) known[type].push(made);
  }
}

function generator(seed) {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let mixed = Math.imul(state ^ (state >>> 15), 1 | state);
    mixed = (mixed + Math.imul(mixed ^ (mixed >>> 7), 61 | mixed)) ^ mixed;
    return ((mixed ^ (mixed >>> 14)) >>> 0) / 4294967296;
  };
}
