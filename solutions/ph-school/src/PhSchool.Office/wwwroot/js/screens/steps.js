import { get, post } from '../api.js';
import { button, done, facts, fill, flagNotes, h, table } from '../dom.js';
import { form } from '../form.js';
import { change, create, enrolmentsOf, forgetPlace, kept, open, sectionList } from '../records.js';
import { grade, ownNames, peso, sectionName, shortDate, sumOf, today, yearName } from '../words.js';
import { statusTag } from './learners.js';

const ORIGINS = [['new', 'New to this school'], ['continuing', 'Continuing from last year'], ['transferred-in', 'Transferred in'], ['returning', 'Returning after some time away']];
export const originWords = code => ORIGINS.find(o => o[0] === code)?.[1] ?? code;

const STEPS = {
  Enrolled: { title: 'Enrol', action: 'Enrol the learner', date: 'Date of enrolment', done: 'is enrolled' },
  Completed: { title: 'Finish the year', action: 'Mark the year as completed', date: 'Last day', done: 'completed the year' },
  TransferredOut: { title: 'Transfer out', action: 'Record the transfer', date: 'Last day here', reason: 'Reason or name of the new school', done: 'is transferred out' },
  Dropped: { title: 'Drop', action: 'Record that the learner dropped', date: 'Last day here', reason: 'Reason', done: 'is dropped' },
  Cancelled: { title: 'Cancel this', action: 'Cancel it', date: 'Last day here', reason: 'Reason', done: 'is cancelled' },
};
const NEXT = { Applied: ['Cancelled'], Assessed: ['Enrolled', 'Cancelled'], Enrolled: ['TransferredOut', 'Dropped', 'Completed', 'Cancelled'] };
// The first day in the section the learner is in now.
const DAY = 'MovedOn';
const HOLDS_THE_YEAR = ['Applied', 'Assessed', 'Enrolled', 'Completed'];

async function seats(office, level) {
  const sections = (await kept('section', { SchoolYear: office.year.id })).filter(s => s.GradeLevel === Number(level));
  const lists = await Promise.all(sections.map(s => sectionList(s.id)));
  const names = ownNames(sections, sectionName);
  return sections.map((s, i) => {
    const taken = lists[i].filter(l => l.status === 'Enrolled').length;
    return [s.id, `${names.get(s.id).replace(`${grade(level)} `, '')}, ${taken}${s.Capacity ? ` of ${s.Capacity}` : ''} enrolled`];
  });
}

async function feesOf(office, level) {
  const fees = (await kept('fee-schedule-line', { SchoolYear: office.year.id })).filter(f => f.GradeLevel === Number(level));
  return fees.length
    ? h('div', { id: 'fees' }, table({ caption: `Fees of ${grade(level)}` }, [{ label: 'Fee', cell: f => f.Name }, { label: 'Amount', num: true, cell: f => peso(f.Amount) }], fees),
      h('p.space-above', null, 'Together ', h('b', { id: 'fees-total' }, peso(sumOf(fees.map(f => f.Amount)))), '. Vouchers and discounts are not taken off here. The cashier charges the fees after the application.'))
    : h('p.note', { id: 'fees' }, `No fees are set for ${grade(level)} yet. The principal sets them before the cashier can charge them.`);
}

async function application(office, learner, after) {
  const fees = h('div.space-above');
  let level = '';
  const node = form({
    fields: [
      { name: 'GradeLevel', label: 'Grade level', type: 'grade', required: true },
      { name: 'Section', label: 'Section', type: 'choice', options: [], hint: 'You can also choose it later, when you enrol.' },
      { name: 'Origin', label: 'The learner is', type: 'choice', options: ORIGINS, required: true },
    ],
    action: 'Save the application',
    async onedit(values) {
      if (values.GradeLevel === level) return;
      level = values.GradeLevel;
      const shown = level;
      const [options, list] = level === '' ? [[], null] : await Promise.all([seats(office, level), feesOf(office, level)]);
      if (shown !== level) return;
      fill(node.box('Section'), [['', options.length ? 'Choose' : 'No section for this level yet'], ...options].map(([v, t]) => h('option', { value: v }, t)));
      fill(fees, list);
    },
    async save(values, key) {
      await create('enrolment', { Learner: learner, SchoolYear: office.year.id, ...values }, key);
      return () => after('The application is saved. The cashier charges the fees next, and then you can enrol.');
    },
  });
  return [h('h4', null, `Apply for ${yearName(office.year.StartYear)}`), node, fees];
}

async function stepForm(office, enrolment, to, after, cancel) {
  const words = STEPS[to];
  const options = to === 'Enrolled' ? await seats(office, enrolment.GradeLevel) : null;
  const dated = !(to === 'Cancelled' && enrolment.state !== 'Enrolled');
  return form({
    fields: [
      dated && { name: 'on', label: words.date, type: 'date', value: to === 'Enrolled' ? today() : '', within: office.year, required: true },
      options && { name: 'sectionId', label: 'Section', type: 'choice', options, value: enrolment.Section, required: true },
      words.reason && { name: 'reason', label: words.reason, type: 'long', required: true, max: 500 },
    ],
    action: words.action, cancel,
    sure: () => to === 'Completed' && {
      title: 'Is the school year over for this learner?', yes: 'Yes, mark it as completed',
      text: 'After this the learner is no longer counted as enrolled and cannot be moved, dropped or transferred in this school year. A mistake can be taken back, with a reason, until the learner has a place in a later year.',
    },
    async save(values, key) {
      const answer = await post(`/api/schools/enrolments/${enrolment.id}/steps`, { to, ...values }, key);
      forgetPlace(enrolment.Learner);
      return () => after(`The learner ${words.done}.`, answer.flags);
    },
  });
}

async function undoCompletion(enrolment, after, cancel) {
  return form({
    fields: [{ name: 'reason', label: 'Why it was a mistake', type: 'long', max: 500, required: true }],
    action: 'Take back the completion', cancel,
    async save({ reason }, key) {
      await post(`/api/schools/enrolments/${enrolment.id}/undo-completion`, { reason }, key);
      forgetPlace(enrolment.Learner);
      return () => after('The learner is enrolled again.');
    },
  });
}

async function moveSection(office, enrolment, after, cancel) {
  return form({
    fields: [{ name: 'Section', label: 'New section', type: 'choice', options: (await seats(office, enrolment.GradeLevel)).filter(o => o[0] !== enrolment.Section), required: true },
      { name: DAY, label: 'First day in the new section', type: 'date', value: today(), within: office.year, required: true, hint: 'Attendance before this day stays with the old section.' }],
    action: 'Move to this section', cancel,
    async save(values, key) {
      const now = await open(enrolment.id);
      await change('enrolment', enrolment.id, { ...now.data, ...values }, now.tag, key);
      return () => after('The learner is moved to the new section.');
    },
  });
}

async function moveDay(office, enrolment, after, cancel) {
  return form({
    fields: [{ name: DAY, label: 'First day in this section', type: 'date', value: enrolment[DAY], within: office.year, required: true, hint: 'Attendance before this day stays with the old section.' }],
    action: 'Save the day', cancel,
    async save(values, key) {
      const now = await open(enrolment.id);
      await change('enrolment', enrolment.id, { ...now.data, ...values }, now.tag, key);
      return () => after('The day of the move is saved.');
    },
  });
}

async function firstDay(office, enrolment, after, cancel) {
  return form({
    fields: [{ name: 'FirstAttendance', label: 'First day the learner was present', type: 'date', value: enrolment.FirstAttendance, within: office.year, required: true, hint: 'The LIS asks for it. It is not the day of enrolment.' }],
    action: 'Save the day', cancel,
    async save(values, key) {
      const now = await open(enrolment.id);
      await change('enrolment', enrolment.id, { ...now.data, ...values }, now.tag, key);
      return () => after('The first day present is saved.');
    },
  });
}

const WAITING = {
  Applied: 'Next, the cashier charges the fees of this grade level. After that the learner can be enrolled.',
  Assessed: 'The fees are on the account. The learner can be enrolled now.',
};

// The learner's place in the chosen school year, and the steps the registrar can take from there.
export async function yearSteps(office, learner, { ondone }) {
  const box = h('section', { id: 'this-year' });
  const mayAct = office.me.can('take_enrolment_step');
  const after = async (text, flags) => { await draw(text, flags); ondone?.(); };

  async function draw(news, flags) {
    const [mine, sections] = await Promise.all([enrolmentsOf(learner, office.year.id), kept('section', { SchoolYear: office.year.id })]);
    const now = mine.find(e => HOLDS_THE_YEAR.includes(e.state)) ?? mine.at(-1);
    const acting = h('div');
    const act = make => async () => { fill(acting, h('div.panel.open', null, await make(unsure => unsure ? draw() : fill(acting)))); acting.querySelector('input,select,textarea')?.focus(); };
    const steps = now && mayAct ? NEXT[now.state] ?? [] : [];
    fill(box, h('h3', null, `School year ${yearName(office.year.StartYear)}`),
      news && h('div.space-below', null, done(news)), flagNotes(flags),
      now && h('div.space-below', null, facts([
        ['Status', statusTag(now.state)],
        ['Grade level', grade(now.GradeLevel)],
        ['Section', sectionName(sections.find(s => s.id === now.Section))],
        ['The learner is', originWords(now.Origin)],
        now.EnrolledOn && ['Enrolled on', shortDate(now.EnrolledOn)],
        now[DAY] && ['In this section since', shortDate(now[DAY])],
        now.FirstAttendance && ['First day present', shortDate(now.FirstAttendance)],
        now.CompletedOn && ['Completed on', shortDate(now.CompletedOn)],
        now.LeftOn && ['Left on', shortDate(now.LeftOn)],
        now.LeaveReason && ['Reason', now.LeaveReason],
      ])),
      now && mayAct && WAITING[now.state] && h('p.space-below', null, WAITING[now.state]),
      steps.length > 0 && h('div.actions', null, steps.map((to, i) => h(i === 0 && to === 'Enrolled' ? 'button.main' : 'button', {
        type: 'button', 'data-step': to, onclick: act(cancel => stepForm(office, now, to, after, cancel)),
      }, STEPS[to].title)),
      now.state === 'Enrolled' && button('Move to another section', act(cancel => moveSection(office, now, after, cancel))),
      now.state === 'Enrolled' && now[DAY] && button('Change the day of the move', act(cancel => moveDay(office, now, after, cancel)), { id: 'move-day' }),
      now.state === 'Enrolled' && office.me.changes('enrolment') && button(now.FirstAttendance ? 'Change the first day present' : 'Set the first day present', act(cancel => firstDay(office, now, after, cancel)), { id: 'first-day' })),
      now?.state === 'Completed' && office.me.can('undo_enrolment_completion') && button('It was completed by mistake', act(cancel => undoCompletion(now, after, cancel)), { id: 'undo-completion' }),
      acting,
      !now && !mayAct && h('p.hint', null, 'Not enrolled in this school year.'),
      mayAct && (!now || !HOLDS_THE_YEAR.includes(now.state)) && await application(office, learner, after));
    box.querySelector('.done')?.focus();
    return now;
  }

  box.current = await draw();
  return box;
}

export const releaseAdvice = async learner => {
  const advice = await get(`/api/schools/learners/${learner}/release`);
  return h('section', { id: 'release' }, h('h3', null, 'Giving out the report card and transfer papers'),
    h('p', null, advice.reason),
    h('p.hint', { id: 'never-held' }, 'An unpaid government voucher is never a reason to hold back a record, an exam or enrolment (RA 12327, section 14a). ',
      advice.rule.status === 'Assumption' ? 'For the family\u2019s own balance the school decides, until an official text has been read.' : `Read in ${advice.rule.title}${advice.rule.paragraph ? `, ${advice.rule.paragraph}` : ''}.`));
};
