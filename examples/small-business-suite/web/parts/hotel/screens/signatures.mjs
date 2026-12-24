import { html } from '../../../shell/kit.mjs';

export const Signatures = ({ names }) => html`<div style=${{ display: 'flex', gap: '48px', marginTop: '48px' }}>${names.map((name) => html`<div style=${{ flex: 1, borderTop: '1px solid #000', textAlign: 'center' }}>${name}</div>`)}</div>`;
