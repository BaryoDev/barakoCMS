import { Refused } from '../api.js';
import { button, fill, h, linkButton, table } from '../dom.js';
import { panel } from '../editor.js';
import { form } from '../form.js';
import { calledOf, change, learner, open, shape } from '../records.js';
import { recordCode, shortDate, today } from '../words.js';

// What stands on the record of one of two learners who were compared and are two children.
export const COMPARED = ['NotTheSameAs', 'ComparedBy', 'ComparedOn'];
const ABOUT_TWO = ['VCH-PROBABLE-DUPLICATE', 'VCH-MAYBE-SAME-CHILD'];
const MOST_PAIRS = 3;

export const mayCompare = async ({ me }) => me.changes('learner') && (await shape('learner')).fields.some(f => f.name === COMPARED[0]);

async function keep(a, b, said, key) {
  for (const [one, other] of [[a, b], [b, a]]) {
    const { data, tag } = await open(one.id);
    if (data.NotTheSameAs && data.NotTheSameAs !== other.id) continue;
    await change('learner', one.id, { ...data, ...said, NotTheSameAs: other.id }, tag, key);
    return one;
  }
  throw new Refused(409, [{ text: 'Both records already name another child they were compared with, and a record holds only one. Tell whoever looks after the system.' }]);
}

// What the two records say, beside each other, to hold against the two birth certificates.
const SAID = [['Last name', 'LastName'], ['First name', 'FirstName'], ['Middle name', 'MiddleName'], ['Birth date', 'BirthDate', shortDate], ['LRN', 'Lrn']];
const besides = held => table({ 'data-two-records': '' }, [{ label: 'On record', cell: ([label]) => label }, ...held.map(l => ({ label: recordCode(l.id), cell: ([, field, show = v => v]) => l[field] ? show(l[field]) : 'None' }))], SAID);

// The buttons under a finding that asks whether learners are one child. `after` gets the news to show.
export function twoChildren(office, f, after) {
  const asked = [...new Map(f.records.filter(r => r.kind === 'Learner' && r.label).map(r => [r.id, r])).values()];
  const pairs = asked.flatMap((a, i) => asked.slice(i + 1).map(b => [a, b]));
  if (!ABOUT_TWO.includes(f.code) || !pairs.length || pairs.length > MOST_PAIRS) return null;
  const working = h('div');
  const ask = ([a, b]) => async () => {
    const held = await Promise.all([learner(a.id), learner(b.id)]);
    fill(working, panel('Are these two different children?', h('div.stacked', null, held.every(Boolean) && besides(held), form({
      fields: [
        { name: 'ComparedOn', label: 'Compared on', type: 'date', required: true, value: today() },
        { name: 'ComparedBy', label: 'Who compared them', type: 'text', max: 200, required: true, value: office.me.displayName },
      ],
      action: 'Yes, two different children', cancel: () => fill(working),
      async save(said, key) {
        const holder = await keep(a, b, said, key);
        return () => after(`${a.label} and ${b.label} are two different children. It is kept on the page of ${holder.label}, ${recordCode(holder.id)}, where you can take it back.`);
      },
    })), 'Say this only after you compared both birth certificates. The check then does not ask about these two again.'));
    working.querySelector('input').focus();
  };
  return h('div.on-screen', null, h('p.actions', null, pairs.map(pair => button(pairs.length === 1 ? 'Two different children, checked' : `${pair[0].label} and ${pair[1].label}: two different children, checked`, ask(pair), { 'data-two': pair.map(r => r.id).join(' ') }))), working);
}

// The same on the page of the learner whose record holds it.
export async function comparedWith(office, id, data, draw) {
  if (!data.NotTheSameAs) return null;
  const other = await learner(data.NotTheSameAs) ? await calledOf(data.NotTheSameAs, office.year) : 'A learner who is not in the records any more';
  const working = h('div');
  const takeBack = () => {
    fill(working, panel(`Ask about ${other} again?`, form({
      fields: [], action: 'Yes, ask again', cancel: () => fill(working),
      async save(values, key) {
        const now = await open(id);
        await change('learner', id, Object.fromEntries(Object.entries(now.data).filter(([field]) => !COMPARED.includes(field))), now.tag, key);
        return () => draw('The voucher check asks about the two again.');
      },
    }), 'The voucher check then asks again whether the two are one child.'));
    working.querySelector('button').focus();
  };
  const by = [data.ComparedBy && `by ${data.ComparedBy}`, data.ComparedOn && `on ${shortDate(data.ComparedOn)}`].filter(Boolean).join(' ');
  return h('div.space-above', { id: 'compared' }, h('p', null, 'Not the same child as ', linkButton(other, () => office.go('learners', { learner: data.NotTheSameAs })), `. Compared ${by}.`),
    office.me.changes('learner') && h('p', null, linkButton('Take this back', takeBack, { id: 'compared-back' })), working);
}
