// A shop from its first day to its last, driven only by the commands of the suite, with a record of its own kept beside it.
// node tools/simulate-shop.mjs [--sales-per-day 20] [--days 60] [--seed 1] [--vat yes|no|later] [--change-after 160] [--lines 5] [--list-cap 200] [--below-zero Warn|Refuse] [--start 2025-01-01] [--seconds 3600] [--state file] [--prove] [--measure yes|only] [--meanwhile 40]
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { deserialize, serialize } from 'node:v8';
import { workMeanwhile } from './simulate-shop/meanwhile.mjs';
import { Chance } from './simulate-shop/numbers.mjs';
import { prove } from './simulate-shop/prove.mjs';
import { Record } from './simulate-shop/record.mjs';
import { Shop } from './simulate-shop/shop.mjs';
import { Year } from './simulate-shop/year.mjs';

const SAVED = ['offset', 'ids', 'packs', 'findings', 'times', 'commandsRun', 'compared', 'cards', 'orders', 'late', 'blind', 'isDayOver'];

async function save(shop, file) {
  const kept = Object.fromEntries(SAVED.map((key) => [key, shop[key]]));
  writeFileSync(file, serialize({ options: shop.options, chance: shop.chance.state, now: shop.now, record: { ...shop.record }, store: await shop.store.exportAll(), ...kept }));
}

async function load(file) {
  const { options, chance, now, record, store, ...kept } = deserialize(readFileSync(file));
  const shop = new Shop(options);
  Object.assign(shop, kept, { now, chance: new Chance(chance), record: Object.assign(new Record(), record) });
  await shop.store.importAll(store);
  return shop;
}

/** Runs until `days` are done or the seconds are up. Gives { shop, findings, isDone, proof, rounds, wrong }. */
export async function simulate({ days = 60, seconds = Infinity, state, onDay, prove: isProof, measure, meanwhile = 0, ...options } = {}) {
  const until = performance.now() + seconds * 1000;
  const shop = state && existsSync(state) ? await load(state) : await new Shop(options).open();
  const year = new Year(shop);
  const isOver = () => shop.offset + (shop.isDayOver ? 1 : 0) >= days;
  while (!isOver() && performance.now() < until) {
    if (shop.isDayOver) shop.offset++;
    shop.isDayOver = false;
    try {
      await year.day();
    } catch (error) {
      shop.differs('the simulator stopped', error.stack);
      break;
    }
    shop.isDayOver = true;
    onDay?.(shop);
  }
  const isDone = isOver();
  if (state && (isDone || shop.isDayOver)) await save(shop, state);
  const { rounds = 0, wrong = [] } = isDone && meanwhile ? await workMeanwhile(shop, year.checks, { more: meanwhile }) : {};
  if (isDone && measure !== 'only') await year.end();
  const proof = isDone && isProof ? await prove(shop, year.checks) : null;
  if (isDone && measure) await year.measure();
  return { shop, findings: [...shop.findings.values()], isDone, proof, rounds, wrong };
}

const ms = (value) => `${value.toFixed(value < 10 ? 1 : 0)} ms`;

export function print({ shop, findings, isDone, proof, rounds, wrong }, write = console.log) {
  const { record, times, options } = shop;
  const slips = [...record.slips.values()];
  const lines = slips.reduce((count, slip) => count + (slip.lines?.length ?? 0), 0);
  write(`Days ${shop.offset + 1}${isDone ? '' : ' (stopped early)'}, seed ${options.seed}, VAT ${options.vat}, sales ${slips.length}, lines ${lines}, commands ${shop.commandsRun}, comparisons ${shop.compared}, differences ${findings.length}`);
  write(Object.entries(record.counts).sort().map(([name, count]) => `${name} ${count}`).join(', '));
  write('Slowest, average and most:');
  for (const [name, { ms: total, calls, most, last }] of [...times].sort((a, b) => b[1].most - a[1].most).slice(0, 80)) write(`  ${name}: ${calls} times, average ${ms(total / calls)}, last ${ms(last.at(-1))}, most ${ms(most)}`);
  for (const one of findings) write(`DIFFERENCE ${one.kind} (${one.count} times, first ${one.date}, last ${one.last})\n  ${one.detail}\n  ${JSON.stringify(one.extra)?.slice(0, 1500)}`);
  if (rounds) write(`Work while balances were kept: ${rounds} rounds, wrong afterwards ${wrong.length}`);
  for (const one of wrong) write(`WRONG ${one}`);
  if (!proof) return;
  const missed = proof.filter((row) => !row.isSeen);
  write(`Changed by one centavo on purpose: ${proof.length} kinds of figures, seen ${proof.length - missed.length}`);
  for (const row of missed) write(`NOT SEEN: ${row.what}`);
  for (const row of proof.filter((one) => one.isSeen && !one.isAnswer)) write(`seen: ${row.what}`);
}

async function main() {
  const text = (value) => ({ type: 'string', default: value });
  const { values } = parseArgs({ options: { 'sales-per-day': text('20'), days: text('60'), seed: text('1'), vat: text('yes'), 'change-after': text('160'), lines: text('0'), 'list-cap': text('10000'), 'below-zero': text('Warn'), start: text('2025-01-01'), seconds: text(''), 'check-every': text('7'), goods: text('0'), state: { type: 'string' }, prove: { type: 'boolean', default: false }, measure: text(''), meanwhile: text('0'), quiet: { type: 'boolean', default: false } } });
  const numbers = Object.fromEntries([['salesPerDay', 'sales-per-day'], ['days', 'days'], ['seed', 'seed'], ['changeAfter', 'change-after'], ['lines', 'lines'], ['listCap', 'list-cap'], ['checkEvery', 'check-every'], ['goods', 'goods']].map(([name, option]) => [name, Number(values[option])]));
  const from = performance.now();
  const said = new Set();
  const onDay = values.quiet ? undefined : (shop) => {
    for (const one of shop.findings.values()) if (!said.has(one.kind)) console.error(`${one.date} ${one.kind}: ${one.detail}`.slice(0, 400));
    for (const kind of shop.findings.keys()) said.add(kind);
    if (shop.offset % 10 === 0) console.error(`${shop.today} ${Math.round((performance.now() - from) / 1000)} s, ${Math.round(process.memoryUsage().rss / 1e6)} MB, differences ${shop.findings.size}`);
  };
  const result = await simulate({ ...numbers, vat: values.vat, belowZero: values['below-zero'], start: values.start, state: values.state, prove: values.prove, measure: values.measure, meanwhile: Number(values.meanwhile), seconds: values.seconds ? Number(values.seconds) : Infinity, onDay });
  print(result);
  console.log(`Time ${Math.round((performance.now() - from) / 1000)} s`);
  process.exitCode = result.findings.length + result.wrong.length > 0 || result.proof?.some((row) => !row.isSeen) ? 1 : 0;
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) await main();
