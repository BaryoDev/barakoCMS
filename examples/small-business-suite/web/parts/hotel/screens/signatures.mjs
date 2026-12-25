import { html } from '../../../shell/kit.mjs';

/** A line for each name to sign on. ['Approved by', 'Noel Baguio'] has the name above the line already. */
export const Signatures = ({ names }) => html`<div style=${{ display: 'flex', gap: '48px', marginTop: '48px', alignItems: 'flex-end' }}>${names.map((name) => [name].flat()).map(([label, who]) => html`<div style=${{ flex: 1, textAlign: 'center' }}>${who}<div style=${{ borderTop: '1px solid #000' }}>${label}</div></div>`)}</div>`;
