import { html, money } from '../../../shell/kit.mjs';

const row = { display: 'flex', justifyContent: 'space-between', gap: 'calc(var(--gap) * 2)', padding: '7px 0' };
const amount = { fontVariantNumeric: 'tabular-nums', whiteSpace: 'nowrap' };

/** A short column of amounts, added up like on paper. rows: [label, amount, 'total' or 'note'] */
export function Sums({ rows, label }) {
  const shown = rows.filter(Boolean);
  return html`<dl aria-label=${label} style=${{ margin: 0 }}>${shown.map(([title, value, look], i) => html`<div key=${`${i}-${title}`} style=${{
    ...row,
    borderTop: look === 'total' ? '2px solid var(--line-strong)' : i > 0 ? '1px solid var(--line)' : 'none',
    fontWeight: look === 'total' ? 700 : 400,
    fontSize: look === 'total' ? '1.25em' : 'inherit',
    color: look === 'note' ? 'var(--muted)' : 'inherit',
  }}>
    <dt style=${{ margin: 0, font: 'inherit', color: 'inherit' }}>${title}</dt><dd style=${{ ...amount, margin: 0 }}>${money(value)}</dd></div>`)}</dl>`;
}
