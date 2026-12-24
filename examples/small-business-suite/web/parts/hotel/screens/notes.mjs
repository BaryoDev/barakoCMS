import { dec, money } from '../../../shell/kit.mjs';

/** One line in the activity log. The log only grows, so a note can never be changed afterwards. */
export async function keepNote(store, ctx, { action, subject, id, detail }) {
  if (!store.definition('auditNote') || !store.can('create', 'auditNote')) return;
  const [me] = await store.list('staff', { where: { UserId: ctx.user.id } });
  const data = { At: new Date(ctx.now).toISOString(), Action: action, Subject: subject, SubjectId: id, Detail: detail, ...(me ? { Staff: me.id } : {}) };
  await store.batch([{ op: 'create', contentType: 'auditNote', id: ctx.id(), data }], { key: ctx.id() });
}

const words = (x) => (x === undefined || x === null || x === '' ? 'no price' : `PHP ${money(x)}`);
export async function priceNote(store, ctx, { subject, id, from, to }) {
  if (words(from) === words(to) || (from !== undefined && to !== undefined && dec(from).eq(dec(to)))) return;
  await keepNote(store, ctx, { action: 'Price changed', subject, id, detail: `From ${words(from)} to ${words(to)}` });
}
