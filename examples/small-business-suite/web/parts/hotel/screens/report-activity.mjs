import { html, useMemo, Columns, Select } from '../../../shell/kit.mjs';
import { activity } from '../../shared/activity.mjs';
import { useRows } from './common.mjs';
import { ReportPrint as PrintSheet, ReportScreen } from './report-kit.mjs';

// A few words that break into two lines, so that all columns fit on a desk screen.
const narrow = (key, title) => ({ key, title, render: (row) => html`<span style=${{ whiteSpace: 'normal' }}>${row[key]}</span>` });
// Only a row that has a page of its own looks like a link.
const about = (navigate) => (row) => (row.place ? html`<button type="button" class="row-open" aria-label=${`Open ${row.subject}`} onClick=${() => navigate(...row.place)}>${row.subject}</button>` : row.subject || '-');
const columnsFor = (navigate) => [
  { key: 'subject', title: 'About', value: (r) => r.subject || '-', wrap: true, render: about(navigate) }, { key: 'when', title: 'When', type: 'datetime', nowrap: true, value: (r) => r.at ?? r.date },
  narrow('name', 'Who'), narrow('action', 'What'), { key: 'detail', title: 'Details', wrap: true, paperWidth: 6 }, narrow('approvedBy', 'Approved by'),
];

/** Who did what that costs money, and why. A row about a bill, a sale or a project opens it. */
export function Activity({ store, ctx, navigate }) {
  const staff = useRows(store, 'staff');
  const columns = useMemo(() => columnsFor(navigate), [navigate]);
  const any = (title, rows) => [{ value: '', label: title }, ...rows];
  return html`<${ReportScreen} ...${{ store, ctx }} title="Activity" name="activity-log" load=${activity} intro="Discounts, cancellations, voids, refunds, price changes and money paid out. Nobody can change this list."
    print=${(p) => html`<${PrintSheet} name="activity-log" ...${p} />`}
    filters=${({ chosen, set, value }) => html`<${Columns} min=${200}>
      <${Select} label="Person" value=${chosen.staff ?? ''} onValue=${(id) => set({ staff: id })} options=${any('Anybody', staff.rows.map((s) => ({ value: s.id, label: s.Name })))} />
      <${Select} label="What was done" value=${chosen.action ?? ''} onValue=${(action) => set({ action })} options=${any('Anything', [...new Set([...(value?.actions ?? []), chosen.action].filter(Boolean))])} /><//>`}
    empty=${{ title: 'Nothing to report on these days', body: 'A discount, a void, a refund or a price change shows here by itself.' }}
    columns=${() => columns}>${() => html`<p class="hint">What somebody tried and was refused is not kept, so it is not in this list.</p>`}<//>`;
}
