import { get } from './api.js';

// The roles every school starts with. Nothing on the server says yet what a role may write, so the
// buttons go by the role; the server refuses what this gets wrong.
const REGISTRAR = '7b1f0c10-52a4-4c0e-9d0a-5c4001000001';
const CASHIER = '7b1f0c10-52a4-4c0e-9d0a-5c4001000002';
const TEACHER = '7b1f0c10-52a4-4c0e-9d0a-5c4001000003';
const PRINCIPAL = '7b1f0c10-52a4-4c0e-9d0a-5c4001000004';
const HEALTH_OFFICER = '7b1f0c10-52a4-4c0e-9d0a-5c4001000006';

const SETUP = ['school-year', 'school-term', 'section', 'subject', 'class', 'document-requirement', 'voucher-programme', 'programme-term', 'slot-allotment'];
const CREATES = {
  [REGISTRAR]: [...SETUP, 'learner', 'guardian', 'learner-document', 'enrolment', 'subsidy-grant', 'billing-statement', 'billing-line', 'billing-summary-line', 'transfer-record', 'health-record'],
  [CASHIER]: ['instalment', 'ledger-entry'],
  [TEACHER]: ['class-record-item', 'score', 'attendance-day'],
  [PRINCIPAL]: [...SETUP, 'school-profile', 'fee-schedule-line', 'payment-plan', 'payment-plan-date', 'tuition-increase', 'tuition-increase-use'],
  [HEALTH_OFFICER]: ['health-record'],
};
const CHANGES_ONLY = { [CASHIER]: ['billing-statement', 'billing-line'] };

export async function whoAmI() {
  const [me, types] = await Promise.all([get('/api/me'), get('/api/contents/types')]);
  const everything = me.capabilities.includes('*');
  const roles = me.roles.map(r => r.id);
  const readable = new Set(types.items.map(t => t.name));
  return {
    ...me,
    isTeacher: roles.includes(TEACHER),
    can: capability => everything || me.capabilities.includes(capability),
    reads: type => readable.has(type),
    creates: type => everything || roles.some(r => CREATES[r]?.includes(type)),
    changes: type => type !== 'ledger-entry' && (everything || roles.some(r => CREATES[r]?.includes(type) || CHANGES_ONLY[r]?.includes(type))),
    roleNames: me.roles.map(r => r.name.replace(/^School /, '')).join(', '),
  };
}
