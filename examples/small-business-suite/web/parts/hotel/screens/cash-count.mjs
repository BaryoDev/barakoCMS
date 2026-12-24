import { html, dec, sum, money, QuantityInput, checkQuantity } from '../../../shell/kit.mjs';

export const PIECES = ['1000', '500', '200', '100', '50', '20', '10', '5', '1', '0.25', '0.10', '0.05', '0.01'];

const count = (text) => (text && !checkQuantity(text, { min: 0, places: 0 }) ? text : '0');
export const countTotal = (pieces) => sum(PIECES.map((p) => dec(p).mul(dec(count(pieces[p])))));
export const countGiven = (pieces) => Object.fromEntries(PIECES.filter((p) => count(pieces[p]) !== '0').map((p) => [p, Number(pieces[p])]));

const grid = { display: 'grid', gridTemplateColumns: 'minmax(70px, auto) minmax(96px, 150px) 1fr', alignItems: 'center', gap: '6px calc(var(--gap) * 2)', maxWidth: '460px' };
const right = { textAlign: 'right', fontVariantNumeric: 'tabular-nums' };
const head = { fontSize: '0.9em', color: 'var(--muted)' };

/** One row for each bill and coin, with the amount it comes to. */
export function CashCount({ value, onValue }) {
  return html`<div style=${grid} role="group" aria-label="Count of bills and coins">
    <span style=${{ ...head, ...right }}>Bill or coin</span><span style=${head}>Pieces</span><span style=${{ ...head, ...right }}>Amount</span>
    ${PIECES.map((piece) => html`
      <strong style=${right}>${money(piece).replace('.00', '')}</strong>
      <${QuantityInput} label=${`Pieces of ${piece}`} hideLabel places=${0} min="0" value=${value[piece] ?? ''} onValue=${(next) => onValue({ ...value, [piece]: next })} />
      <span style=${right}>${money(dec(piece).mul(dec(count(value[piece]))))}</span>`)}
    <strong style=${{ gridColumn: '1 / -1', display: 'flex', justifyContent: 'space-between', borderTop: '2px solid var(--line-strong)', padding: '8px 0' }}>
      <span>Cash counted</span><span style=${right} role="status">${money(countTotal(value))}</span></strong>
  </div>`;
}
