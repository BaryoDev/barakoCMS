import { get } from '../api.js';
import { facts, flagNotes, h, table, top } from '../dom.js';
import { recordList } from '../list.js';
import { kept, shape } from '../records.js';
import { byName, grade, peso, plainWords, sectionName, shortDate, sumOf, yearName } from '../words.js';
import { partButtons } from './parts.js';

const levels = r => r.FromGrade == null && r.ToGrade == null ? 'Every grade level'
  : r.FromGrade === r.ToGrade ? grade(r.FromGrade) : `${r.FromGrade == null ? 'Up' : `From ${grade(r.FromGrade)}`} to ${r.ToGrade == null ? 'the last level' : grade(r.ToGrade)}`;
const inYear = office => ({ where: { SchoolYear: office.year.id }, editing: { fixed: { SchoolYear: office.year.id } } });
const optionWords = async (type, field) => {
  const { fields } = await shape(type);
  return new Map((fields.find(f => f.name === field).options ?? []).map(o => [o.value, o.label.replace(/^Lrn/, 'LRN')]));
};

async function years(office) {
  return [
    await recordList(office, {
      type: 'school-year', title: 'School years', one: 'a school year', sort: (a, b) => a.StartYear - b.StartYear, redrawAll: async (text, id) => { await office.chooseYears(); await office.redraw(text, id); },
      columns: [
        { label: 'School year', cell: y => yearName(y.StartYear) }, { label: 'First day', cell: y => shortDate(y.StartsOn) ?? 'Not set' }, { label: 'Last day', cell: y => shortDate(y.EndsOn) ?? 'Not set' },
        { label: 'Ages counted on', cell: y => shortDate(y.AgeCutOff) }, { label: 'Enrolment opens', cell: y => shortDate(y.EnrolmentOpensOn) },
      ],
    }),
    office.year && await recordList(office, {
      type: 'school-term', title: `Terms of ${yearName(office.year.StartYear)}`, one: 'a term', ...inYear(office), sort: (a, b) => a.Number - b.Number,
      note: 'Teachers type scores for one term at a time.',
      columns: [{ label: 'Term', cell: t => t.Name }, { label: 'Number', cell: t => String(t.Number) }, { label: 'First day', cell: t => shortDate(t.StartsOn) }, { label: 'Last day', cell: t => shortDate(t.EndsOn) }, { label: 'Class days', num: true, cell: t => t.ClassDays == null ? 'Not set' : String(t.ClassDays) }],
    }),
    office.year && office.me.reads('grading-policy') && await recordList(office, {
      type: 'grading-policy', title: `How grades are worked out in ${yearName(office.year.StartYear)}`, one: 'the grading rules', most: 1, ...inYear(office),
      note: 'How the school adopted the DepEd order on grading, and its answers where no official text was found. Ask the division office before you answer one.',
      empty: 'Not recorded yet. The grades use the order as it is written.',
      editing: { fixed: { SchoolYear: office.year.id }, labels: GRADING, hints: { ApprovalNumber: 'Only when the school changed something and that was approved.', IntermediateRounding: LEFT_EMPTY, HalfRounding: LEFT_EMPTY, LowestGradePlace: LEFT_EMPTY, PartsOrder: LEFT_EMPTY } },
      columns: [{ label: 'The order is used', cell: p => plainWords(p.Adoption) }, { label: 'Approved on', cell: p => shortDate(p.ApprovedOn) }, { label: 'Passing grade', cell: p => p.PassMark == null ? '' : String(p.PassMark) }],
    }),
  ];
}

const LEFT_EMPTY = 'Left empty, the most likely answer is used and the grades say so.';
const GRADING = {
  Adoption: 'How the school uses the order', ApprovalNumber: 'Number of the approval', PassMark: 'Passing grade', IntermediateRounding: 'Round percentages before they are added', HalfRounding: 'A grade of exactly one half goes',
  LowestGradePlace: 'Where the lowest grade is used', PartsOrder: 'A learning area with parts is averaged', RemedialGradeIsRounded: 'Round the grade after remedial classes',
};

async function sections(office) {
  const own = await kept('section', { SchoolYear: office.year.id });
  const sectionOf = id => own.find(s => s.id === id);
  const subjects = await kept('subject');
  const list = await recordList(office, {
    type: 'section', title: 'Sections', one: 'a section', ...inYear(office), redrawAll: office.redraw, sort: (a, b) => a.GradeLevel - b.GradeLevel || byName(a.Name, b.Name),
    columns: [{ label: 'Section', cell: s => [sectionName(s), s.TrackStrand && h('small', null, s.TrackStrand)] }, { label: 'Adviser', cell: s => s.AdviserName ?? 'Name not typed yet' }, { label: 'Can take attendance', cell: s => s.Adviser ? 'Yes' : 'Nobody yet' }, { label: 'Seats', cell: s => s.Capacity ? String(s.Capacity) : 'No limit set' }],
  });
  const taught = await recordList(office, {
    type: 'subject', title: 'Subjects', one: 'a subject', redrawAll: office.redraw, sort: (a, b) => byName(a.Name, b.Name), note: 'One list for the whole school, used in every year.',
    columns: [{ label: 'Subject', cell: s => s.Name }, { label: 'Short code', cell: s => s.Code }],
  });
  const classes = await recordList(office, {
    type: 'class', title: 'Classes', one: 'a class', keep: c => sectionOf(c.Section), note: 'One subject in one section with its teacher. Only this teacher can type its scores.', editing: { agree: LATE_CLASS },
    sort: (a, b) => sectionOf(a.Section).GradeLevel - sectionOf(b.Section).GradeLevel || byName(sectionOf(a.Section).Name, sectionOf(b.Section).Name),
    columns: [{ label: 'Subject', cell: c => subjects.find(s => s.id === c.Subject)?.Name }, { label: 'Section', cell: c => sectionName(sectionOf(c.Section)) }, { label: 'Teacher', cell: c => c.TeacherName ?? 'Name not typed yet' }],
  });
  return [list, taught, classes];
}

const LATE_CLASS = {
  field: 'AcceptOpenAverages', title: 'Every term of this section is locked. Add a class all the same?', yes: 'Yes, add the class',
  text: 'The new class has no grades yet. Until it has them and its terms are locked, nobody in this section has a general average, and nobody can be promoted. The grades of the other classes stay as they are.',
};
const NEEDED_FOR = { applying: 'To apply', assessment: 'Before the fees', enrolment: 'To enrol' };

const papers = async office => recordList(office, {
  type: 'document-requirement', title: `Papers asked for in ${yearName(office.year.StartYear)}`, one: 'a paper', ...inYear(office), sort: (a, b) => byName(a.Name, b.Name),
  note: 'The registrar ticks these on the page of each learner.',
  columns: [{ label: 'Paper', cell: r => r.Name }, { label: 'Needed', cell: r => NEEDED_FOR[r.NeededFor] }, { label: 'For', cell: r => levels(r) }, { label: 'Missing paper', cell: r => r.Blocks ? 'The learner waits' : 'Only reported' }],
});

async function fees(office) {
  const totals = rows => rows.length > 0 && h('div.gap', null, table({ id: 'fee-totals', caption: 'Together for one learner' }, [
    { label: 'Grade level', cell: ([level]) => grade(level) }, { label: 'Fees', num: true, cell: ([, sum]) => peso(sum) },
  ], [...new Set(rows.map(r => r.GradeLevel))].map(level => [level, sumOf(rows.filter(r => r.GradeLevel === level).map(r => r.Amount))])));
  const plans = await kept('payment-plan', { SchoolYear: office.year.id });
  return [
    await recordList(office, {
      type: 'fee-schedule-line', title: `Fees of ${yearName(office.year.StartYear)}`, one: 'a fee', ...inYear(office), sort: (a, b) => a.GradeLevel - b.GradeLevel || byName(a.Code, b.Code),
      note: 'A change here does not change what is already charged to a learner.', more: totals,
      columns: [{ label: 'Fee', cell: f => [f.Name, h('small', null, f.Code)] }, { label: 'Grade level', cell: f => grade(f.GradeLevel) }, { label: 'Amount', num: true, cell: f => peso(f.Amount) }, { label: 'Due on', cell: f => shortDate(f.DueOn) ?? 'By the plan' }],
    }),
    office.me.reads('payment-plan') && await recordList(office, {
      type: 'payment-plan', title: 'Payment plans', one: 'a payment plan', ...inYear(office), redrawAll: office.redraw, sort: (a, b) => byName(a.Name, b.Name),
      columns: [{ label: 'Plan', cell: p => p.Name }, { label: 'Down payment', num: true, cell: p => p.DownPayment == null ? 'None' : peso(p.DownPayment) }, { label: 'Down payment due', cell: p => shortDate(p.DownPaymentOn) }],
    }),
    office.me.reads('payment-plan-date') && await Promise.all(plans.map(p => recordList(office, {
      type: 'payment-plan-date', id: `dates-${p.id}`, title: `Due dates of ${p.Name}`, one: 'a due date', where: { Plan: p.id }, editing: { fixed: { Plan: p.id } }, sort: (a, b) => a.Number - b.Number,
      columns: [{ label: 'Payment', cell: d => String(d.Number) }, { label: 'Due on', cell: d => shortDate(d.DueOn) }],
    }))),
  ];
}

const termValue = t => [t.On && shortDate(t.On), t.Amount != null && peso(t.Amount), t.Count != null && String(t.Count), t.Yes != null && (t.Yes ? 'Yes' : 'No'), t.Text && plainWords(t.Text)].filter(Boolean).join(', ');

async function programmes(office) {
  const list = await kept('voucher-programme', { SchoolYear: office.year.id });
  const [names, sure] = await Promise.all([optionWords('programme-term', 'Term'), optionWords('programme-term', 'SourceStatus')]);
  return [
    await recordList(office, {
      type: 'voucher-programme', title: `Voucher programmes of ${yearName(office.year.StartYear)}`, one: 'a programme', ...inYear(office), redrawAll: office.redraw, sort: (a, b) => byName(a.Name, b.Name),
      columns: [{ label: 'Programme', cell: p => p.Name }, { label: 'Short code', cell: p => p.Code }],
    }),
    ...await Promise.all(list.map(async p => h('div.stacked', null,
      await recordList(office, {
        type: 'programme-term', id: `rules-${p.id}`, title: `Rules of ${p.Name}`, one: 'a rule', where: { Programme: p.id }, sort: (a, b) => byName(a.Term, b.Term),
        editing: { fixed: { Programme: p.id }, note: 'Fill in only the boxes that fit the rule, such as the date of a cut-off. Say where the value was read. The check calls a value from anything but an official text a warning at most.' },
        columns: [{ label: 'Rule', cell: t => names.get(t.Term) ?? plainWords(t.Term) }, { label: 'Value', cell: termValue }, { label: 'For', cell: t => levels(t) }, { label: 'Where from', cell: t => [t.SourceTitle, h('small', null, sure.get(t.SourceStatus) ?? plainWords(t.SourceStatus))] }],
      }),
      await recordList(office, {
        type: 'slot-allotment', id: `slots-${p.id}`, title: `Slots of ${p.Name}`, one: 'an allotment', where: { Programme: p.id }, editing: { fixed: { Programme: p.id }, hints: { GradeLevel: 'Leave it empty when the slots are for the whole school.' } },
        columns: [{ label: 'For', cell: s => s.GradeLevel == null ? 'The whole school' : grade(s.GradeLevel) }, { label: 'Slots', num: true, cell: s => String(s.Slots) }],
      })))),
  ];
}

const profile = async office => recordList(office, {
  type: 'school-profile', title: 'The school, as printed on forms', one: 'the school details', most: 1, empty: 'Nothing typed yet. The official forms leave these parts blank until it is.',
  columns: [
    { label: 'Name', cell: p => p.Name }, { label: 'School ID', cell: p => p.SchoolId }, { label: 'Region and division', cell: p => [p.Region, p.Division, p.District].filter(Boolean).join(', ') },
    { label: 'Address', cell: p => p.Address }, { label: 'School head', cell: p => p.SchoolHead },
  ],
});

async function increase(office) {
  const [report, own, uses] = await Promise.all([get(`/api/schools/tuition-increase?schoolYear=${office.year.StartYear}`), kept('tuition-increase', { SchoolYear: office.year.id }), optionWords('tuition-increase-use', 'Use')]);
  const words = code => uses.get(code) ?? plainWords(code.replace(/([a-z])([A-Z])/g, '$1-$2').toLowerCase());
  return [
    h('section', null, h('h3', { class: 'space-below' }, `Tuition increase of ${report.schoolYear}`),
      report.isRecorded && facts([['Brought in', report.broughtIn == null ? null : peso(report.broughtIn)], ['Used so far', peso(report.used)], ['Not used yet', report.notYetUsed == null ? null : peso(report.notYetUsed)]]),
      flagNotes(report.flags),
      report.minimums.length > 0 && h('div.space-above', null, table({ caption: 'Least that must go to each use', id: 'minimums' }, [
        { label: 'Use', cell: m => [words(m.use), h('small', null, `At least ${m.percent} percent, ${m.rule.title}`)] }, { label: 'At least', num: true, cell: m => m.least == null ? 'Not known yet' : peso(m.least) },
        { label: 'Used', num: true, cell: m => peso(m.used) }, { label: 'Still short', num: true, cell: m => m.short == null ? '' : peso(m.short) },
      ], report.minimums))),
    await recordList(office, {
      type: 'tuition-increase', title: 'The increase', one: 'the increase', most: 1, ...inYear(office), redrawAll: office.redraw, empty: 'No increase is recorded for this year.',
      columns: [{ label: 'Consulted on', cell: i => shortDate(i.ConsultedOn) ?? 'Not recorded' }, { label: 'Who was told', cell: i => i.WhoWasTold }, { label: 'Brought in', num: true, cell: i => i.AmountBroughtIn == null ? 'Not known yet' : peso(i.AmountBroughtIn) }],
    }),
    own.length > 0 && await recordList(office, {
      type: 'tuition-increase-use', title: 'What it was used for', one: 'a use', where: { Increase: own[0].id }, editing: { fixed: { Increase: own[0].id } }, redrawAll: office.redraw,
      columns: [{ label: 'Use', cell: u => [words(u.Use), h('small', null, u.Description)] }, { label: 'Amount', num: true, cell: u => peso(u.Amount) }, { label: 'Spent on', cell: u => shortDate(u.SpentOn) }],
    }),
  ];
}

const PARTS = [
  { id: 'years', label: 'Years and terms', type: 'school-year', draw: years, anyYear: true },
  { id: 'sections', label: 'Sections and classes', type: 'section', draw: sections },
  { id: 'papers', label: 'Papers', type: 'document-requirement', draw: papers },
  { id: 'fees', label: 'Fees', type: 'fee-schedule-line', draw: fees },
  { id: 'programmes', label: 'Voucher programmes', type: 'voucher-programme', draw: programmes },
  { id: 'profile', label: 'School details', type: 'school-profile', draw: profile, anyYear: true },
  { id: 'increase', label: 'Tuition increase', type: 'tuition-increase', draw: increase },
];

export const setup = {
  id: 'setup', label: 'School set-up', shows: me => me.creates('school-year'),
  async draw(office, { part }) {
    const parts = PARTS.filter(p => office.me.reads(p.type));
    const open = parts.find(p => p.id === part) ?? parts[0];
    return [
      top('School set-up', 'Set up a new school year from left to right. Nothing here can be erased, only changed.'),
      partButtons(office, 'setup', parts, open),
      open.anyYear || office.year ? h('div.stacked.wider', { id: `part-${open.id}` }, await open.draw(office)) : h('p.note', null, 'Add a school year first, under Years and terms.'),
    ];
  },
};
