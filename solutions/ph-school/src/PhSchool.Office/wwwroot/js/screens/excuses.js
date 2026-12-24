import { button, fill, h, linkButton, table } from '../dom.js';
import { panel } from '../editor.js';
import { form } from '../form.js';
import { all, change, create, open, staffMember } from '../records.js';
import { byName } from '../words.js';

const TYPE = 'score-excuse';
const standing = rows => rows.filter(e => !e.Cancelled);

export const readExcuses = page => page.office.me.reads(TYPE) ? all(TYPE, { Class: page.cls.id }) : [];
export const excusedCells = (rows, nameOf) => new Set(standing(rows).map(e => nameOf(e.Item, e.Enrolment)));

// Who is excused from what in the open term. Whoever records an excuse is the one who approved it.
export async function excusesOf(page, items, mayBeExcused, working) {
  const { office: { me }, term } = page;
  const inTerm = standing(page.excuses).filter(e => items.some(i => i.id === e.Item));
  const mayChange = me.creates(TYPE) && !page.isLocked();
  if (!inTerm.length && !mayChange) return null;
  const itemOf = e => items.find(i => i.id === e.Item);
  const nameOf = e => page.learners.find(l => l.enrolmentId === e.Enrolment)?.displayName ?? 'A learner who is no longer on this list';
  const people = me.can('read_staff_list') ? new Map(await Promise.all([...new Set(inTerm.map(e => e.ApprovedBy))].filter(Boolean).map(async id => [id, (await staffMember(id))?.displayName]))) : new Map();
  const show = node => { fill(working, node); node.querySelector('select,button').focus(); node.scrollIntoView({ block: 'nearest' }); };
  const close = () => fill(working);
  const saved = async news => { page.excuses = page.sheet = null; await page.draw(news); };

  const add = () => show(panel('Excuse a learner from an item', form({
    fields: [
      { name: 'Enrolment', label: 'Learner', type: 'choice', options: mayBeExcused.map(l => [l.enrolmentId, l.displayName]), required: true },
      { name: 'Item', label: 'Excused from', type: 'choice', options: items.map(i => [i.id, i.Title]), required: true },
      { name: 'Reason', label: 'Why', type: 'long', max: 500, required: true, hint: 'It is kept with your name, as the one who approved it.' },
    ],
    action: 'Excuse the learner', cancel: close,
    async save(values, key) {
      // One entry stands for a learner and an item, so an excuse that was cancelled is used again.
      const before = page.excuses.find(e => e.Item === values.Item && e.Enrolment === values.Enrolment && e.Cancelled);
      if (before) {
        const now = await open(before.id);
        await change(TYPE, before.id, { ...now.data, ...values, Cancelled: false }, now.tag, key);
      } else await create(TYPE, { Class: page.cls.id, ...values }, key);
      return () => saved(`${nameOf(values)} is excused from ${itemOf(values).Title}.`);
    },
  }), 'The item is then left out for this learner, and no score is asked for it. A learner who has a score for it cannot be excused until the teacher takes the score back.'));

  const cancel = e => show(panel(`Cancel the excuse of ${nameOf(e)} from ${itemOf(e).Title}?`, form({
    fields: [], action: 'Yes, cancel the excuse', cancel: close,
    async save(values, key) {
      const now = await open(e.id);
      await change(TYPE, e.id, { ...now.data, Cancelled: true }, now.tag, key);
      return () => saved(`The excuse is cancelled. ${itemOf(e).Title} counts for ${nameOf(e)} again.`);
    },
  }), 'The item counts for this learner again, and the grade waits for a score. The excuse stays on record as cancelled.'));

  return h('section.space-above', { id: 'excuses' },
    h('div.top', null, h('div', null, h('h3', null, 'Excused')), mayChange && items.length > 0 && mayBeExcused.length > 0 && button('Excuse a learner', add, { id: 'excuse' })),
    table({ id: 'excused', empty: `Nobody is excused in the ${term.Name.toLowerCase()}.` }, [
      { label: 'Learner', cell: nameOf }, { label: 'From', cell: e => itemOf(e).Title }, { label: 'Why', cell: e => e.Reason },
      ...(people.size ? [{ label: 'Approved by', cell: e => people.get(e.ApprovedBy) }] : []),
      ...(mayChange ? [{ label: '', cell: e => linkButton('Cancel the excuse', () => cancel(e), { 'aria-label': `Cancel the excuse of ${nameOf(e)} from ${itemOf(e).Title}` }) }] : []),
    ], inTerm.sort((a, b) => byName(nameOf(a), nameOf(b)))));
}
