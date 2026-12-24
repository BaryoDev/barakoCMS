import { html, Columns, Select } from '../../../shell/kit.mjs';
import { activityLog } from '../reports.mjs';
import { useRows } from './common.mjs';
import { ReportPrint as PrintSheet, ReportScreen } from './report-kit.mjs';

const OPENS = [['Bill ', 'hotel-bill'], ['Shift ', 'hotel-shift']];
const placeOf = (row) => (row.subjectId ? OPENS.find(([start]) => row.subject.startsWith(start))?.[1] : null);

/** Who changed what, and why. Notes about a bill or a shift open it. */
export function Activity({ store, ctx, navigate }) {
  const staff = useRows(store, 'staff');
  const any = (title, rows) => [{ value: '', label: title }, ...rows];
  return html`<${ReportScreen} ...${{ store, ctx }} title="Activity" name="activity-log" load=${activityLog} intro="Voids, refunds, price changes and everything else that needed a reason. Nobody can change this list."
    print=${(p) => html`<${PrintSheet} name="activity-log" ...${p} />`}
    filters=${({ chosen, set, value }) => html`<${Columns} min=${200}>
      <${Select} label="Person" value=${chosen.staff ?? ''} onValue=${(id) => set({ staff: id })} options=${any('Anybody', staff.rows.map((s) => ({ value: s.id, label: s.Name })))} />
      <${Select} label="What was done" value=${chosen.action ?? ''} onValue=${(action) => set({ action })} options=${any('Anything', [...new Set([...(value?.actions ?? []), chosen.action].filter(Boolean))])} /><//>`}
    onOpen=${(row) => placeOf(row) && navigate(placeOf(row), { id: row.subjectId })} openLabel="Open" empty=${{ title: 'Nothing to report on these days', body: 'A void, a refund or a price change shows here by itself.' }}
    columns=${() => [{ key: 'subject', title: 'About', value: (r) => r.subject || '-', wrap: true }, { key: 'at', title: 'When', type: 'datetime' }, { key: 'name', title: 'Who' }, { key: 'action', title: 'What' }, { key: 'detail', title: 'Details', wrap: true }, { key: 'approvedBy', title: 'Approved by' }]} />`;
}
