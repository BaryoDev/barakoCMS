import { Refused, get } from '../api.js';
import { button, fill, h, linkButton, message, select, top } from '../dom.js';
import { kept } from '../records.js';
import { byName, count, sectionName, yearName } from '../words.js';

const PAGE = 50;
const WHOLE = 'school';

const whereOf = l => l.section ? `${l.gradeLevel} ${l.section}` : l.gradeLevel;

// What to put right before somebody types the learners in the LIS. It never signs in there.
export async function lisPart(office, { section = '', page = 1 }) {
  const sections = (await kept('section', { SchoolYear: office.year.id })).sort((a, b) => a.GradeLevel - b.GradeLevel || byName(a.Name, b.Name));
  const go = more => office.go('forms', { part: 'lis', section, ...more });
  const box = h('div', { id: 'lis' });
  if (section) fill(box, await answerFor(office, section, page, go));
  return [
    top(`Check the learners for the LIS, ${yearName(office.year.StartYear)}`, 'It looks for what the guides of DepEd say the LIS refuses. It does not sign in to the LIS and sends nothing there. You type or upload the learners there yourself.'),
    h('div.space-below', null, h('label', { for: 'lis-section' }, 'Learners of'),
      select([['', 'Choose'], ...sections.map(s => [s.id, sectionName(s)]), [WHOLE, 'The whole school']], section, { id: 'lis-section', onchange: e => go({ section: e.target.value, page: 1 }) })),
    box,
  ];
}

async function answerFor(office, section, page, go) {
  const where = section === WHOLE ? `schoolYear=${office.year.StartYear}` : `sectionId=${encodeURIComponent(section)}`;
  let answer;
  try {
    answer = await get(`/api/schools/lis/check?${where}&page=${page}&pageSize=${PAGE}`);
  } catch (problem) {
    if (!(problem instanceof Refused) || ![404, 409, 422].includes(problem.status)) throw problem;
    return message('The learners cannot be checked', problem.reasons.map(r => r.text));
  }
  const last = Math.max(1, Math.ceil(answer.totalItems / PAGE));
  return [
    h('p.space-below', { role: 'status', id: 'lis-counts' }, answer.learners === 0 ? 'Nobody is enrolled there yet.'
      : `${count(answer.learners, 'learner')} looked at: ${count(answer.errors, 'mistake')} and ${count(answer.warnings, 'warning')}.`),
    h('p.note.space-below', null, answer.note),
    byLearner(answer.items).map(found => ofLearner(office, found)),
    last > 1 && h('div.actions', null, page > 1 && button('Before', () => go({ page: page - 1 }), { id: 'lis-before' }), h('span', null, `Page ${page} of ${last}`), page < last && button('Next', () => go({ page: page + 1 }), { id: 'lis-next' })),
  ];
}

// The answer lists all of one learner after another.
function byLearner(items) {
  const groups = [];
  for (const f of items) if (groups.at(-1)?.[0].learner.enrolmentId === f.learner.enrolmentId) groups.at(-1).push(f); else groups.push([f]);
  return groups;
}

const ofLearner = (office, found) => h(`article.finding.${found.some(f => f.severity === 'Error') ? 'Error' : 'Warning'}`, null,
  h('b', null, `${found[0].learner.name}, ${whereOf(found[0].learner)}`),
  h('ul.what', null, found.map(f => h('li', { 'data-code': f.code }, h('p', null, h('b', null, f.severity === 'Error' ? 'Mistake: ' : 'Look at this: '), f.problem), h('p', null, f.action),
    f.others.length > 0 && h('p', null, 'Together with ', f.others.map((o, i) => [i > 0 && ', ', linkButton(`${o.name}, ${whereOf(o)}`, () => office.go('learners', { learner: o.learnerId }))]), '.'),
    h('p.hint', null, `${f.source.title}${f.source.paragraph ? `, ${f.source.paragraph}` : ''}${f.source.status === 'Assumption' ? '. No official text confirmed it.' : ''}`)))),
  h('p.space-above', null, linkButton('Open the learner', () => office.go('learners', { learner: found[0].learner.learnerId }))));
