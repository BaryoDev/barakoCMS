import { html, useState, useEffect, useRef, Notice, dec, sum, money, qty } from '../../../shell/kit.mjs';
import { CHARGE_KINDS, DISCOUNT_KINDS, plural } from './common.mjs';
import { Sums } from './sums.mjs';

const PAUSE = 200;

/** Runs a command without saving it and prices the charges it would post. The command and the store's formulas are the ones that will be used. */
export async function priceOf(store, command, input, ctx) {
  return pricedSteps(store, (await command(store, input, ctx)).steps);
}

/** The charges among these steps, as the store will price them. */
export function pricedSteps(store, steps) {
  const lines = steps.filter((s) => s.op === 'create' && s.contentType === 'folioLine').map((s) => s.data);
  return Promise.all(lines.map((data) => store.preview('folioLine', data)));
}

const addUp = (lines, field) => sum(lines.map((l) => l[field] ?? 0));
const addedVat = (lines) => sum(lines.filter((l) => !l.PriceIncludesVat).map((l) => l.VatAmount ?? 0));

export function totalsOfLines(lines) {
  return {
    gross: addUp(lines, 'Gross'), lessVat: addUp(lines, 'LessVat'), statutory: addUp(lines, 'StatutoryDiscount'), other: addUp(lines, 'OtherDiscount'),
    service: addUp(lines, 'ServiceCharge'), addedVat: addedVat(lines), total: addUp(lines, 'LineTotal'),
  };
}

const what = (line) => (['Room', 'Function'].includes(line.Kind) ? line.Description : line.Description || CHARGE_KINDS[line.Kind]);

/** Lines that read the same are shown once with their count: three nights in room 101, not three rows. */
export function groupLines(lines) {
  const groups = new Map();
  for (const line of lines) {
    const key = `${line.Room ?? ''}|${line.Kind}|${line.UnitPrice}|${line.Kind === 'Room' ? '' : line.Description}`;
    const group = groups.get(key) ?? { title: what(line), kind: line.Kind, lines: [] };
    group.lines.push(line);
    groups.set(key, group);
  }
  return [...groups.values()].map((g) => ({ ...g, amount: addUp(g.lines, 'Gross'), count: g.lines.length }));
}

const percentOf = (lines) => {
  const rate = lines.find((l) => dec(l.EntitledGross ?? 0).cmp(0) > 0)?.DiscountRate;
  return rate ? qty(dec(rate).mul(100)) : '';
};
const shareOf = (lines) => lines.find((l) => dec(l.EntitledGross ?? 0).cmp(0) > 0 && Number(l.Entitled) < Number(l.People));

export function shareText(lines) {
  const shared = shareOf(lines);
  if (!shared) return '';
  const part = addUp(lines, 'EntitledGross');
  return `${shared.Entitled} of ${plural(shared.People, 'guest')} ${Number(shared.Entitled) === 1 ? 'is' : 'are'} entitled, so the discount is worked out on a share of ${money(part)}.`;
}

export function explain(lines) {
  const t = totalsOfLines(lines);
  const said = [`${lines.every((l) => l.Kind === 'Room') ? 'Room' : 'Charges'} ${money(t.gross)}`];
  if (!t.lessVat.isZero()) said.push(`less VAT ${money(t.lessVat)}`);
  if (!t.statutory.isZero()) said.push(`less ${percentOf(lines)} percent ${money(t.statutory)}`);
  if (!t.other.isZero()) said.push(`less discount ${money(t.other)}`);
  if (!t.addedVat.isZero()) said.push(`plus VAT ${money(t.addedVat)}`);
  if (!t.service.isZero()) said.push(`plus service charge ${money(t.service)}`);
  return `${said.join(', ')}, to pay ${money(t.total)}.`;
}

export function usePrice(store, ctx, command, input) {
  const [state, setState] = useState({ lines: null, error: '' });
  const newest = useRef(0);
  const key = input ? JSON.stringify(input) : '';
  useEffect(() => {
    const mine = ++newest.current;
    if (!key) { setState({ lines: null, error: '' }); return undefined; }
    const timer = setTimeout(async () => {
      let next;
      try { next = { lines: await priceOf(store, command, input, ctx), error: '' }; } catch (error) { next = { lines: null, error: error.message }; }
      if (mine === newest.current) setState(next);
    }, PAUSE);
    return () => clearTimeout(timer);
  }, [key, store, command]);
  useEffect(() => () => { newest.current = -1; }, []);
  return state;
}

export function PriceBreakdown({ lines, paid, both }) {
  const t = totalsOfLines(lines);
  const rows = [
    ...groupLines(lines).map((g) => [g.count > 1 ? `${g.title}, ${g.count} x ${money(g.lines[0].Gross)}` : g.title, g.amount]),
    !t.lessVat.isZero() && ['Less VAT', t.lessVat.neg()],
    !t.statutory.isZero() && [`Less ${percentOf(lines)} percent`, t.statutory.neg()],
    !t.other.isZero() && ['Less discount', t.other.neg()],
    !t.addedVat.isZero() && ['Plus VAT', t.addedVat],
    !t.service.isZero() && ['Plus service charge', t.service],
    ['To pay', t.total, 'total'],
    paid && !dec(paid).isZero() && ['Deposit now', dec(paid).neg()],
    paid && !dec(paid).isZero() && ['Left to pay later', t.total.sub(dec(paid))],
  ];
  const share = shareText(lines);
  const used = [...new Set(lines.map((l) => l.DiscountKind).filter((k) => k && k !== 'None'))].map((k) => DISCOUNT_KINDS[k]).join(' and ');
  return html`<div><${Sums} rows=${rows} label="Price" /><p class="hint" role="status">${both && used ? `Discount used, because it gives the lower price: ${used}. ` : ''}${share ? `${share} ` : ''}${t.gross.eq(t.total) ? '' : explain(lines)}</p></div>`;
}

export function PricePreview({ price, paid, both, waiting = 'The price shows here as soon as there is something to price.' }) {
  if (price.error) return html`<${Notice} tone="wait" title="No price yet">${price.error}<//>`;
  if (!price.lines?.length) return html`<p class="hint">${waiting}</p>`;
  return html`<${PriceBreakdown} lines=${price.lines} paid=${paid} both=${both} />`;
}
