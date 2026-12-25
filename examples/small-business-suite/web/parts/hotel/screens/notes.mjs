import { dec, money } from '../../../shell/kit.mjs';

/** One line in the activity log. The log only grows, so a note can never be changed afterwards. */
export async function keepNote(store, ctx, { action, subject, id, detail }) {
  if (!store.definition('auditNote') || !store.can('create', 'auditNote')) return;
  const [me] = await store.list('staff', { where: { UserId: ctx.user.id } });
  const data = { At: new Date(ctx.now).toISOString(), Action: action, Subject: subject, SubjectId: id, Detail: detail, ...(me ? { Staff: me.id } : {}) };
  await store.batch([{ op: 'create', contentType: 'auditNote', id: ctx.id(), data }], { key: ctx.id() });
}

const amount = (x, none) => (x === undefined || x === null || x === '' ? none : `PHP ${money(x)}`);

async function changeNote(store, ctx, { action, subject, id, from, to }) {
  if (from !== to) await keepNote(store, ctx, { action, subject, id, detail: `From ${from} to ${to}` });
}
const amountNote = (action, none) => (store, ctx, { subject, id, from, to }) => changeNote(store, ctx, { action, subject, id, from: amount(from, none), to: amount(to, none) });

export const priceNote = amountNote('Price changed', 'no price');
export const limitNote = amountNote('Credit limit changed', 'no limit');

const share = ({ Percent, Amount }) => [Percent && `${dec(Percent)} percent`, Amount && `${amount(Amount)} a booking`].filter(Boolean).join(' and ') || 'nothing';
export const commissionNote = (store, ctx, { subject, id, from, to }) => changeNote(store, ctx, { action: 'Commission changed', subject, id, from: share(from), to: share(to) });
