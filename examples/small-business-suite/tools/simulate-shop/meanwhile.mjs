// Somebody works while the balances are being kept. Work is put after the reads of the keeping, one read after the other, and what was kept must still be
// right: today's work does not change how many entries the kept month has, so nothing would ever correct a wrong balance.
import { keepBalances } from '../../web/parts/shared/keep-balances.mjs';
import { ANSWERS } from './answers.mjs';
import { monthOf, plus } from './numbers.mjs';
import { firstDifference } from './shop.mjs';
import * as office from './office.mjs';
import * as stockroom from './stockroom.mjs';
import * as till from './till.mjs';

const LOOKED_AT = ['stockAt', 'valuation', 'trialTo', 'receivables', 'payables'];
const [OWNER, MORNING, LATE] = [0, 2, 3];
const ALL = { upTo: 1e7 };
const MOST_READS = 40;

const onAccount = (shop, shift) => till.sellOne(shop, shift, { count: 3, onAccount: true });
const sale = async (shop, { today }) => {
  await onAccount(shop, today);
  await till.collect(shop, today);
};
const ANY = [
  sale, (shop, { late }) => onAccount(shop, late), (shop, { late }) => till.collect(shop, late), (shop, { today }) => till.voidSale(shop, today), (shop, { late }) => till.voidSale(shop, late),
  (shop, { today }) => till.returnGoods(shop, today, till.soldBefore(shop, today, { old: true })), (shop, { late }) => till.returnGoods(shop, late, till.soldBefore(shop, late, { old: true })),
  (shop) => stockroom.buyDirectly(shop), (shop) => stockroom.sendBack(shop), (shop, { today }) => stockroom.paySupplier(shop, today), (shop) => stockroom.adjust(shop), (shop) => stockroom.transfer(shop),
  (shop) => office.writeEntry(shop), (shop, { until }) => office.writeEntry(shop, until), (shop) => office.catchUp(shop, { all: true }), (shop, { today }) => office.payVoucher(shop, today),
];

/**
 * Gives `run` the store as another device has it, and does `work` after the reads that `isHere(number)` names. The device waits meanwhile, because the
 * store in memory has one person signed in. Gives the types that were read there.
 */
async function during(shop, run, isHere, work) {
  const { store } = shop;
  const places = [];
  let count = 0;
  let turn = Promise.resolve();
  const owner = shop.users[OWNER];
  const inTurn = (call, isRead) => (...args) => {
    const answer = turn.then(async () => {
      store.user = owner;
      const found = await call.apply(store, args);
      if (isRead && isHere(count++)) {
        places.push(`${count - 1} ${args[0]}`);
        await work();
        store.user = owner;
      }
      return found;
    });
    turn = answer.catch(() => {});
    return answer;
  };
  const calls = { list: inTurn(store.list, true), get: inTurn(store.get), batch: inTurn(store.batch) };
  await run(new Proxy(store, {
    get(target, name) {
      if (calls[name]) return calls[name];
      const value = Reflect.get(target, name, target);
      return typeof value === 'function' ? value.bind(target) : value;
    },
  }));
  return places;
}

const forget = async (store) => store.adopt({ remove: (await store.list('keptBalance', ALL)).map(({ id }) => id) });

/** Keeps every balance anew while somebody works. */
async function keepWhile(shop, isHere, work) {
  const { store } = shop;
  await forget(store);
  const heads = async () => (await store.list('keptBalance', { where: { Part: 0 }, ...ALL })).length;
  store.user = shop.users[OWNER];
  const places = await during(shop, (device) => keepBalances(device, shop.ctxOf(OWNER)), isHere, work);
  store.user = shop.users[OWNER];
  return { places, kept: await heads() };
}

/** Each figure of the kept month is read while somebody sells today, one sale after each read in turn. No sale of today changes any of them. */
async function readWhile(shop, shifts, names) {
  const wrong = [];
  let rounds = 0;
  for (const name of names) {
    const { read, shape, own } = ANSWERS[name];
    for (let places = [name], number = 0; places.length > 0 && number < MOST_READS; number++, rounds++) {
      const args = { date: shifts.until, to: shifts.until };
      let raw;
      places = await during(shop, async (device) => { raw = await read(device, args, shop.ctxOf(OWNER), shop); }, (at) => at === number, () => sale(shop, shifts));
      const difference = firstDifference(own(shop.record, args, shop), shape(raw, args, shop));
      if (difference) wrong.push(`${name} read during a sale, after read ${places.join(', ')}: ${JSON.stringify(difference)}`);
    }
  }
  return { rounds, wrong };
}

/** What is wrong at the end of the kept month and around it. */
async function lookAfter(shop, checks, until, places) {
  const { findings } = shop;
  shop.findings = new Map();
  try {
    for (const date of [plus(until, -2), until, plus(until, 1)]) await checks.all(LOOKED_AT, { date, to: date });
    return [...shop.findings.values()].map(({ kind, detail }) => `after read ${places.join(', ')}: ${kind} ${detail}`);
  } finally {
    shop.findings = findings;
  }
}

/**
 * Gives { rounds, kept, wrong }, `kept` being how many balances were kept. First one sale after each read in turn, then `more` rounds with any work after some of the reads, then
 * the reports of the kept month read while somebody sells, with balances and, for the stock, without any. The kept month must be open.
 */
export async function workMeanwhile(shop, checks, { more = 0 } = {}) {
  const { chance } = shop;
  shop.offset++;
  shop.at('08:00');
  const until = plus(`${monthOf(shop.today)}-01`, -1);
  const shifts = { until, today: await till.openShift(shop, { user: MORNING, drawer: 'Main' }), late: await till.openShift(shop, { user: LATE, drawer: 'Paper', date: until }) };
  const wrong = [];
  let [reads, kept] = [0, 0];
  for (let places = [until]; places.length > 0; reads++) {
    const round = await keepWhile(shop, (number) => number === reads, () => sale(shop, shifts));
    places = round.places;
    kept += round.kept;
    wrong.push(...await lookAfter(shop, checks, until, places));
  }
  for (let round = 0; round < more; round++) {
    const { places, kept: held } = await keepWhile(shop, () => chance.is(0.12), () => chance.one(ANY)(shop, shifts));
    kept += held;
    wrong.push(...await lookAfter(shop, checks, until, places));
  }
  const seen = await readWhile(shop, shifts, LOOKED_AT);
  await forget(shop.store);
  const again = await readWhile(shop, shifts, ['stockAt', 'valuation']);
  wrong.push(...seen.wrong, ...again.wrong);
  await till.closeShift(shop, shifts.today);
  await till.closeShift(shop, shifts.late);
  return { rounds: reads - 1 + more + seen.rounds + again.rounds, kept, wrong };
}
