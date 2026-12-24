import { Refused, get } from '../api.js';
import { button, done, facts, fill, h, linkButton, message, table, top } from '../dom.js';
import { editor, panel } from '../editor.js';
import { form } from '../form.js';
import { recordList } from '../list.js';
import { once } from '../once.js';
import { calledOf, change, create, enrolmentsOf, kept, learner, open } from '../records.js';
import { byName, grade, recordCode, shortDate, today, yearName } from '../words.js';
import { COMPARED, comparedWith } from './compared.js';
import { statusTag } from './learners.js';
import { outsideGrades } from './outside.js';
import { releaseAdvice, yearSteps } from './steps.js';

// Not a rule of anybody, only wide enough for a child in school, to catch weight and height typed in each other's box.
const farFrom = (least, most, what) => value => value < least || value > most ? `Children in school mostly have a ${what} between ${least} and ${most}.` : '';

const NEEDED_FOR = { applying: 'to apply', assessment: 'before the fees', enrolment: 'to enrol' };

export async function learnerPage(office, id) {
  const { me } = office;
  const it = await learner(id);
  if (!it) return [top('Learner'), message('This learner is not in the records of your school', []), back(office)];
  const papers = h('div');
  const past = h('div.stacked');
  const drawPast = async () => { if (me.can('read_learner_record')) fill(past, await history(id), await releaseAdvice(id)); };
  const [name, steps, told, people, moved, measured, outside] = await Promise.all([
    calledOf(id, office.year),
    office.year && me.reads('enrolment') && yearSteps(office, id, { ondone: () => Promise.all([drawPapers(office, id, papers), drawPast()]) }),
    details(office, id), me.reads('guardian') && family(office, id), me.reads('transfer-record') && transfers(id, office), me.can('read_health_records') && measurings(office, id),
    office.year && me.reads('outside-grade') && me.reads('class') && me.reads('enrolment') && outsideGrades(office, id),
    drawPast(), me.reads('learner-document') && office.year && drawPapers(office, id, papers),
  ]);
  return [
    h('p', null, back(office)),
    top(h('span.name', { id: 'learner-name' }, name), null, h('div.actions', null,
      me.can('read_all_grades') && steps?.current?.Section && button('Report card', () => office.go('cards', { section: steps.current.Section, enrolment: steps.current.id })),
      me.can('read_statement_of_account') && button('Open the account', () => office.go('payments', { learner: id })))),
    h('div.two.even', null,
      h('div.stacked', null, steps, papers, outside),
      h('div.stacked', null, told, people, past, moved, measured)),
  ];
}

const back = office => linkButton('Back to all learners', () => office.go('learners'), { id: 'back' });

async function details(office, id) {
  const box = h('section', { id: 'details' });
  async function draw(news) {
    const data = await learner(id);
    const edit = async () => {
      const node = await editor({ type: 'learner', id, office, leaveOut: COMPARED, cancel: () => draw(), after: async () => {
        fill(document.getElementById('learner-name'), await calledOf(id, office.year));
        await draw('The change is saved.');
      } });
      fill(box, panel('Change the details', node));
      node.querySelector('input').focus();
    };
    const compared = await comparedWith(office, id, data, draw);
    const row = (label, field, show = v => v) => field in data ? [label, show(data[field])] : null;
    fill(box, h('h3', null, 'Details'), news && h('div.space-below', null, done(news)), facts([
      ['Last name', data.LastName], ['First name', data.FirstName], row('Middle name', 'MiddleName'), row('Name extension', 'NameExtension'),
      row('LRN', 'Lrn') ?? (office.me.creates('learner') ? ['LRN', 'None yet'] : null),
      ['Sex', data.Sex === 'male' ? 'Male' : 'Female'], row('Birth date', 'BirthDate', shortDate), row('Mother\u2019s maiden name', 'MothersMaidenName'), row('Mother tongue', 'MotherTongue'), row('Address', 'Address'), row('Health notes', 'HealthNotes'),
      ['In this system', recordCode(id)],
    ]), compared, office.me.changes('learner') && h('p.space-above', null, button('Change the details', edit, { id: 'edit-details' })));
    if (news) box.querySelector('.done').focus();
  }
  await draw();
  return box;
}

const family = (office, id) => recordList(office, {
  type: 'guardian', title: 'Parents and guardians', one: 'a parent or guardian', where: { Learner: id }, editing: { fixed: { Learner: id } }, empty: 'Nobody is recorded yet.',
  columns: [
    { label: 'Name', cell: g => [g.Name, h('small', null, g.Relationship)] },
    { label: 'Contact', cell: g => [g.Phone, g.Email].filter(Boolean).join(', ') },
  ],
});

const transfers = (id, office) => recordList(office, {
  type: 'transfer-record', title: 'From another school', one: 'a transfer record', where: { Learner: id }, editing: { fixed: { Learner: id } }, empty: 'Nothing recorded. Fill this in for a learner who came from another school with a voucher.',
  columns: [
    { label: 'School ID', cell: t => t.OtherSchoolId },
    { label: 'Last year there', cell: t => `${yearName(t.LastSchoolYear)}, ${grade(t.GradeLevel)}` },
    { label: 'Voucher billed there', cell: t => t.BilledThere == null ? 'Not known yet' : t.BilledThere ? 'Yes' : 'No' },
  ],
});

const notReadable = rows => rows?.length > 0 && h('div.note.bad.space-below', null, h('p', null, h('b', null, 'Something stored here cannot be read, so it is not shown.')), h('ul.plain', null, rows.map(r => h('li', null, r.message))));

async function history(id) {
  const record = await get(`/api/schools/learners/${id}/record`);
  return h('section', { id: 'history' }, h('h3', null, 'Every school year here'),
    notReadable(record.notReadable),
    record.flags.length > 0 && h('div.note.space-below', null, record.flags.map(f => h('p', null, f.message))),
    table({ empty: 'No enrolment yet.' }, [
      { label: 'School year', cell: e => e.schoolYear },
      { label: 'Section', cell: e => e.section ? `${grade(e.gradeLevel)} ${e.section}` : grade(e.gradeLevel) },
      { label: 'Status', cell: e => statusTag(e.status) },
    ], record.enrolments));
}

async function drawPapers(office, id, box, news) {
  const year = office.year.id;
  const [asked, held, enrolments] = await Promise.all([kept('document-requirement', { SchoolYear: year }), kept('learner-document', { Learner: id }), enrolmentsOf(id, year)]);
  const enrolment = enrolments.find(e => !['Cancelled', 'Dropped', 'TransferredOut'].includes(e.state));
  const wanted = asked.filter(r => !enrolment || ((r.FromGrade ?? 0) <= enrolment.GradeLevel && enrolment.GradeLevel <= (r.ToGrade ?? 12) && (!r.Origin || r.Origin === enrolment.Origin)));
  const counted = held.filter(d => !d.SchoolYear || d.SchoolYear === year);
  const rows = [
    ...wanted.map(r => ({ code: r.Code, name: r.Name, need: `Needed ${NEEDED_FOR[r.NeededFor]}${r.Blocks ? '' : ', but it stops nothing'}` })),
    ...counted.filter(d => !wanted.some(r => r.Code === d.Kind)).map(d => ({ code: d.Kind, name: asked.find(r => r.Code === d.Kind)?.Name ?? d.Kind, need: 'Not on the list of this grade level' })),
  ].sort((a, b) => byName(a.name, b.name));
  const trouble = h('div');
  const save = async (row, status, key) => {
    const there = counted.find(d => d.Kind === row.code);
    if (there) {
      const now = await open(there.id);
      const data = { ...now.data, Status: status };
      if (status === 'received') data.ReceivedOn ??= today(); else delete data.ReceivedOn;
      await change('learner-document', there.id, data, now.tag, key);
    } else await create('learner-document', { Learner: id, Kind: row.code, SchoolYear: year, Status: status, ...(status === 'received' && { ReceivedOn: today() }) }, key);
    return `${row.name} is marked ${status}.`;
  };
  for (const row of rows) row.save = once((status, key) => save(row, status, key));
  const mark = async (row, status) => {
    try {
      const { answer } = await row.save(status);
      await drawPapers(office, id, box, answer);
      box.querySelector(`[data-paper="${CSS.escape(row.code)}"] [aria-pressed=true]`)?.focus();
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      const note = message('The paper was not marked', problem.reasons.map(r => r.text));
      fill(trouble, note);
      note.focus();
    }
  };
  const mayMark = office.me.changes('learner-document');
  const cameIn = row => counted.find(d => d.Kind === row.code && d.Status === 'received');
  const askDay = row => {
    const there = cameIn(row);
    const node = form({
      fields: [{ name: 'day', label: `Day on which it came in: ${row.name}`, type: 'date', value: there.ReceivedOn, odd: day => day > today() && 'It is after today.', required: true }],
      action: 'Save the day', cancel: () => fill(trouble),
      async save({ day }, key) {
        const now = await open(there.id);
        await change('learner-document', there.id, { ...now.data, ReceivedOn: day }, now.tag, key);
        return () => drawPapers(office, id, box, `The day of ${row.name} is saved.`);
      },
    });
    fill(trouble, h('div.panel.open', null, node));
    node.querySelector('input').focus();
  };
  const statusOf = row => counted.find(d => d.Kind === row.code)?.Status ?? 'pending';
  fill(box, h('section', { id: 'papers' }, h('h3', null, 'Papers'),
    h('p.hint.space-below', { role: 'status' }, news),
    rows.length === 0 ? h('p.hint', null, 'The school has not listed the papers it asks for in this school year. That is under School set-up.')
      : h('ul.roll', null, rows.map(row => h('li', { 'data-paper': row.code }, h('span.name', null, row.name, h('small', null, row.need),
          cameIn(row) && h('small', null, cameIn(row).ReceivedOn ? `Came in on ${shortDate(cameIn(row).ReceivedOn)}` : 'The day it came in is not known'), cameIn(row) && mayMark && linkButton('Change the day', () => askDay(row), { 'aria-label': `Change the day of ${row.name}` })),
        mayMark ? h('div.mark', { role: 'group', 'aria-label': row.name }, [['pending', 'Missing'], ['received', 'Received'], ['waived', 'Waived']].map(([status, text]) => h('button', {
          type: 'button', class: status === 'pending' ? 'a' : null, 'aria-pressed': String(statusOf(row) === status), onclick: () => mark(row, status),
        }, text))) : h('span', null, statusOf(row) === 'pending' ? 'Missing' : statusOf(row) === 'received' ? 'Received' : 'Waived')))),
    trouble));
}

async function measurings(office, id) {
  const box = h('section', { id: 'measurings' });
  const enrolment = office.year && (await enrolmentsOf(id, office.year.id)).find(e => e.state === 'Enrolled');
  async function draw(news) {
    const { measurings: rows, notReadable: broken } = await get(`/api/schools/learners/${id}/health`);
    // Nobody reads a health record as an entry, only here, so there is no version to send back with a change.
    const measure = old => {
      const node = form({
        fields: [
          { name: 'MeasuredOn', label: 'Measured on', type: 'date', value: old?.measuredOn ?? today(), within: office.year, required: true },
          { name: 'WeightKg', label: 'Weight in kilograms', type: 'number', value: old?.weightKg, unit: 'kg', odd: farFrom(10, 120, 'weight in kilograms'), required: true },
          { name: 'HeightCm', label: 'Height in centimetres', type: 'number', value: old?.heightCm, unit: 'cm', odd: farFrom(75, 200, 'height in centimetres'), required: true },
          { name: 'Remarks', label: 'Remarks', max: 500, value: old?.remarks },
        ],
        action: old ? 'Save the change' : 'Save the measuring', cancel: () => draw(),
        async save(values, key) {
          if (old) await change('health-record', old.id, { Enrolment: old.enrolmentId, ...values }, null, key);
          else await create('health-record', { Enrolment: enrolment.id, ...values }, key);
          return () => draw(old ? 'The measuring is changed.' : 'The measuring is saved.');
        },
      });
      fill(box, panel(old ? 'Change a measuring' : 'Add a measuring', node));
      node.querySelector('input').focus();
    };
    fill(box, h('h3', null, 'Weight and height'), h('p.hint.space-below', null, 'Private health data of a child, for School Form 8 only.'), news && h('div.space-below', null, done(news)), notReadable(broken),
      table({ empty: 'Nothing measured yet.' }, [
        { label: 'Date', cell: m => shortDate(m.measuredOn) }, { label: 'Weight', num: true, cell: m => `${m.weightKg} kg` }, { label: 'Height', num: true, cell: m => `${m.heightCm} cm` },
        { label: 'Remarks', cell: m => m.remarks },
        ...(office.me.changes('health-record') ? [{ label: '', cell: m => linkButton('Change', () => measure(m), { 'aria-label': `Change the measuring of ${shortDate(m.measuredOn)}` }) }] : []),
      ], rows),
      enrolment && office.me.creates('health-record') && h('p.space-above', null, button('Add a measuring', () => measure())));
  }
  await draw();
  return box;
}
