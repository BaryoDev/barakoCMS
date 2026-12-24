import { button, done, fill, h, mainButton, message, table, top } from '../dom.js';
import { Refused, ask as askServer, post } from '../api.js';
import { form } from '../form.js';
import { once } from '../once.js';
import { forget, kept, learners, nameOf } from '../records.js';
import { changed, settled } from '../work.js';
import { count, grade, peso, sumOf, today, yearName } from '../words.js';

const WORKING = 'charging';

/*
 * A whole grade level can take minutes, and is one step to the server: either everybody is charged or nobody.
 * So what a person who closes the page needs to know is how to look, and that looking and charging again are safe.
 */
async function whileWorking(place, title, work, whenClosed) {
  const box = h('div.note.space-above', { id: 'working', role: 'status', tabindex: '-1' }, h('p', null, h('b', null, title)), h('p', null, 'This can take a minute or two for a large grade level. Keep this page open until it says that it is done.'), whenClosed && h('p', null, whenClosed));
  fill(place, box);
  box.focus();
  box.scrollIntoView({ block: 'nearest' });
  const rest = [...document.querySelectorAll('#view form, #preview, .bar-below')];
  for (const part of rest) part.inert = true;
  if (whenClosed) changed(WORKING, 'The fees are still being charged. Leave this page? If you do, open Charge fees again and look who is charged.');
  try { return await work(); } finally { settled(WORKING); box.remove(); for (const part of rest) part.inert = false; }
}

async function draw(office) {
  if (!office.year) return [top('Charge fees', 'There is no school year yet.')];
  const where = { SchoolYear: office.year.id };
  const [plans, enrolments] = await Promise.all([kept('payment-plan', where), kept('enrolment', where)]);
  const waiting = level => enrolments.filter(e => e.GradeLevel === level && e.state === 'Applied').length;
  const levels = [...new Set(enrolments.filter(e => e.state === 'Applied').map(e => e.GradeLevel))].sort((a, b) => a - b);
  const result = h('div', { id: 'result' });

  const look = form({
    fields: [
      { name: 'gradeLevel', label: 'Grade level', type: 'grade', required: true, value: levels[0] },
      { name: 'on', label: 'Date of the charges', type: 'date', value: today(), within: office.year, required: true },
      { name: 'planId', label: 'Payment plan', type: 'choice', options: plans.map(p => [p.id, p.Name]), value: plans[0]?.id, hint: 'It sets the due dates. Without one, each fee is due on its own date.' },
    ],
    action: 'Show what will be charged',
    onedit: () => fill(result),
    async save(values) {
      const ask = { schoolYear: office.year.StartYear, ...values };
      const preview = await whileWorking(result, `Working out the fees of ${grade(ask.gradeLevel)}. Nothing is charged yet.`, () => askServer('/api/schools/assessments', { ...ask, dryRun: true }));
      const { byId } = preview.assessed.length || preview.notDone.length ? await learners() : {};
      return () => { fill(result, show(ask, preview, byId)); result.querySelector('[tabindex]')?.focus(); };
    },
  });

  const waitingFor = (list, byId) => list.length ? h('div.note.space-above', { id: 'not-done' }, list.map(n => h('p', null, h('b', null, nameOf(byId.get(n.learnerId))), `: ${n.reason}`))) : null;

  function show(ask, preview, byId) {
    if (!preview.assessed.length) return h('div', { tabindex: '-1' }, h('div.note.space-above', { id: 'nothing' }, `Nothing to charge in ${grade(ask.gradeLevel)}. ${count(preview.alreadyDone.length, 'learner')} already charged.`), waitingFor(preview.notDone, byId));
    const out = new Set();
    const send = once((leaveOut, key) => post('/api/schools/assessments', { ...ask, leaveOut }, key));
    const trouble = h('div');
    const go = mainButton('', charge, { id: 'charge' });
    const label = () => { const n = preview.assessed.length - out.size; go.textContent = `Charge ${count(n, 'learner')}`; go.disabled = n === 0; };
    async function charge() {
      const n = preview.assessed.length - out.size;
      go.disabled = true;
      try {
        const { answer, late } = await whileWorking(trouble, `Charging ${count(n, 'learner')} of ${grade(ask.gradeLevel)}.`, () => send([...out]),
          'If it was closed anyway, open Charge fees again and press "Show what will be charged". Whoever is not in that list is charged already. Nobody is ever charged twice for the same fee.');
        forget('enrolment', 'ledger-entry', 'instalment');
        const box = done(h('p', null, h('b', null, `${count(answer.assessed.length, 'learner')} charged ${peso(sumOf(answer.assessed.map(a => a.charged)))}.`)), 'The registrar can enrol them now.', late && 'This was done the first time you pressed. What you ticked after that is not in it.');
        fill(result, box);
        box.focus();
      } catch (problem) {
        if (!(problem instanceof Refused)) throw problem;
        const box = message('Nobody was charged', problem.reasons.map(r => r.text));
        fill(trouble, box);
        box.focus();
        label();
      }
    }
    label();
    return h('section.gap', { tabindex: '-1' }, h('p.space-below', null, 'Nothing is charged yet. Take the tick away from a learner who has to wait, for example for a paper.'),
      table({ id: 'preview', caption: `${grade(ask.gradeLevel)}, ${yearName(office.year.StartYear)}` }, [
        { label: 'Learner', cell: a => h('label.tick', null, h('input', { type: 'checkbox', checked: true, onchange: e => { if (e.target.checked) out.delete(a.enrolmentId); else out.add(a.enrolmentId); label(); } }), nameOf(byId.get(a.learnerId))) },
        { label: 'Fees', num: true, cell: a => peso(a.charged) }, { label: 'Voucher', num: true, cell: a => peso(a.subsidised) }, { label: 'Due dates', num: true, cell: a => String(a.instalments) },
      ], preview.assessed), waitingFor(preview.notDone, byId), trouble, h('div.actions.bar-below', null, go, button('Do not charge', () => fill(result))));
  }

  return [
    top('Charge fees', 'Puts the fees, vouchers and due dates on the accounts of one grade level. Running it again charges only who is new.'),
    h('p.space-below', { id: 'waiting' }, levels.length ? `Waiting for their fees: ${levels.map(l => `${grade(l)}, ${count(waiting(l), 'learner')}`).join('. ')}.` : 'Nobody is waiting for fees in this school year.'),
    look, result,
  ];
}

export const charges = { id: 'charges', label: 'Charge fees', shows: me => me.can('assess_grade_level'), draw };
