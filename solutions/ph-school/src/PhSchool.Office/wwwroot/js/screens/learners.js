import { Refused } from '../api.js';
import { button, fill, h, linkButton, mainButton, message, table, top } from '../dom.js';
import { editor, panel } from '../editor.js';
import { find, placeName } from '../records.js';
import { count, statusKind, statusWords, yearName } from '../words.js';
import { COMPARED } from './compared.js';
import { learnerPage } from './learner.js';

export const statusTag = status => h(`span.tag.${statusKind(status)}`, { 'data-status': status }, statusWords(status));

// Nobody is listed before something is typed, so a school of any size opens at once.
export function learnerSearch(office, { onpick, action, note }) {
  const results = h('div', { id: 'found' });
  const seesDates = office.me.reads('learner');
  let asked = 0;
  let waiting;

  async function look(text, page = 1, before = []) {
    const mine = ++asked;
    const words = text.trim();
    if (words.length < 2) { results.classList.remove('busy'); fill(results, h('p.hint', { role: 'status' }, 'Type at least two letters to begin.')); return; }
    let content;
    try {
      const { rows, total } = await find(words, office.year, { page, seesDates });
      if (mine !== asked) return;
      const all = [...before, ...rows];
      content = [
        h('p.hint.space-below', { role: 'status' }, `${count(total, 'learner')} found.`),
        table({ id: 'learners', empty: 'No learner matches. Try only part of the name.' }, [
          { label: 'Name', cell: r => linkButton(r.name, () => onpick(r), { 'data-learner': r.id }) },
          ...(all.some(r => r.lrn) ? [{ label: 'LRN', cell: r => r.lrn ?? 'None yet' }] : []),
          { label: office.year ? `In ${yearName(office.year.StartYear)}` : 'This year', cell: r => r.status ? [statusTag(r.status), h('small', null, placeName(r))] : 'Not enrolled' },
        ], all),
        all.length < total && h('p.space-above', null, button(`Show ${Math.min(rows.length, total - all.length)} more`, () => look(text, page + 1, all))),
      ];
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      if (mine !== asked) return;
      content = message('The search did not work', problem.reasons.map(r => r.text), h('p.actions.space-above', null, button('Search again', () => look(text))));
    }
    results.classList.remove('busy');
    fill(results, content);
  }

  const search = h('input', { id: 'search', type: 'search', autocomplete: 'off', oninput: () => {
    clearTimeout(waiting);
    results.classList.add('busy');
    waiting = setTimeout(() => look(search.value), 250);
  } });
  look('');
  return [h('div.top', null, h('div', null, h('label', { for: 'search' }, 'Find a learner by name or whole LRN'), search, note && h('p.hint', null, note)), action), results];
}

async function list(office) {
  const adding = h('div');
  const add = async () => {
    const node = await editor({
      type: 'learner', office, leaveOut: ['HealthNotes', ...COMPARED], action: 'Add the learner', cancel: () => fill(adding),
      after: id => office.go('learners', { learner: id }, 'The learner is added. The next step is the application.'),
    });
    fill(adding, panel('Add a learner', node, 'Look for the name first, so nobody is added twice.'));
    node.querySelector('input').focus();
  };
  return [
    top('Learners', office.year ? null : 'Set up a school year first, so learners can be enrolled in it.'),
    adding,
    learnerSearch(office, {
      onpick: r => office.go('learners', { learner: r.id }),
      action: office.me.creates('learner') && mainButton('Add a learner', add, { id: 'add-learner' }),
    }),
  ];
}

export const learners = {
  id: 'learners', label: 'Learners', shows: me => me.reads('learner') && me.can('search_learners'),
  draw: (office, { learner }) => learner ? learnerPage(office, learner) : list(office),
};

