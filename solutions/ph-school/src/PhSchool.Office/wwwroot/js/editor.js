import { Refused } from './api.js';
import { h } from './dom.js';
import { form } from './form.js';
import { byTyping, calledOf, change, create, kept, open, shape, staff, staffMember } from './records.js';
import { byName, sectionName, spaced, yearName } from './words.js';

const LABELS = {
  Lrn: 'LRN', NameExtension: 'Name extension', AdviserName: 'Name of the adviser, as printed', TeacherName: 'Name of the teacher, as printed',
  AgeCutOff: 'Day on which ages are counted', EnrolmentOpensOn: 'First day of enrolment', StartsOn: 'First day', EndsOn: 'Last day', StartYear: 'Year it starts in',
  WithdrawnSubsidyDueDays: 'Days to pay a withdrawn subsidy', WithdrawnSubsidyDueOn: 'Or one date for it', SchoolId: 'School ID', Code: 'Short code',
  Blocks: 'Stops the step while it is missing', FromGrade: 'From grade level', ToGrade: 'To grade level', Origin: 'Only for', Remainder: 'Odd centavos go to',
  PostFrom: 'First date of entries on the accounts', PostUntil: 'Last date of entries on the accounts', DownPaymentOn: 'Down payment is due on', DueOn: 'Due on', Program: 'Short code of the programme', Capacity: 'Seats', TrackStrand: 'Track and strand', Yes: 'Yes or no', On: 'Date', Text: 'Words',
  SourceStatus: 'How sure the school is', SourceTitle: 'Where it was read', SourceParagraph: 'Paragraph', SourceUrl: 'Address of the text',
  WhoWasTold: 'Who was told', AmountBroughtIn: 'Amount it brought in', BilledThere: 'Billed at the other school', OtherSchoolId: 'School ID of the other school',
  MothersMaidenName: 'Mother\u2019s maiden name', LastSchoolYear: 'Year its last school year started', DocumentsCompleteOn: 'Papers complete on',
};
const HINTS = {
  Lrn: '12 digits. Leave it empty until DepEd issues one.', NameExtension: 'Such as Jr. or III.', StartYear: 'For 2027-2028, type 2027.',
  TrackStrand: 'Only for Grade 11 and Grade 12. Type it the way your school writes it, since the school forms print it exactly like this. Leave it empty for other grade levels.',
  Capacity: 'Without it the system cannot tell when the section is full.', WithdrawnSubsidyDueDays: 'Fill in one of the two, or neither.', HealthNotes: 'Only the registrar sees this.',
  PostFrom: 'Left empty, it is 1 June of the year before.', PostUntil: 'Left empty, it is 31 May two years after the school year.',
  Remainder: 'When the fees do not split evenly.', AgeCutOff: 'DepEd sets it for each school year. Type the date of your year.',
  Blocks: 'Yes means the learner waits. No means the paper is only reported as missing.', Program: 'The same code everywhere, such as sample-voucher.',
  ClassDays: 'How many days have classes in this term. A report card tells the attendance only when every one of them is marked.',
  WeightGroup: 'Only when the grades say that the name of the subject does not tell it.', PartOf: 'Only for a part of a learning area, such as Music in MAPEH.',
  TermsTaught: 'Such as 1,2. Left empty, it is taught in every term.', Units: 'Only for senior high school.',
  DocumentsCompleteOn: 'The days a programme takes to pay are counted from here.',
};
const GRADE_FIELDS = ['GradeLevel', 'FromGrade', 'ToGrade'];

const labelFor = async (type, year) => {
  const inYear = where => kept(where, year ? { SchoolYear: year } : {});
  switch (type) {
    case 'school-year': return (await kept(type)).map(y => [y.id, yearName(y.StartYear)]);
    case 'section': return (await inYear(type)).map(s => [s.id, sectionName(s)]);
    case 'subject': return (await kept(type)).map(s => [s.id, s.Name]);
    case 'voucher-programme': case 'payment-plan': return (await inYear(type)).map(p => [p.id, p.Name]);
    case 'billing-statement': return (await inYear(type)).map(b => [b.id, b.Number]);
    default: return (await kept(type)).map(e => [e.id, e.Name ?? e.Title ?? e.Code ?? e.id]);
  }
};

// Too many to list, so the server looks for what is typed. Only the one stored now is read by its id.
async function learnerField(field, base, office, value) {
  const ofYear = field.referenceType === 'enrolment';
  const learnerId = value && (ofYear ? (await open(value)).data.Learner : value);
  return {
    ...base, type: 'pick', find: byTyping(office, ofYear ? l => l.status !== 'Cancelled' && l.enrolmentId : undefined),
    options: value ? [[value, await calledOf(learnerId, office.year)]] : [],
  };
}

const teaches = person => Number(person.roles.some(r => r.includes('Teacher')));

async function toField(field, { office, year = office?.year?.id, labels = {}, hints = {}, choices = {} }, value) {
  const base = { name: field.name, label: labels[field.name] ?? LABELS[field.name] ?? spaced(field.name), hint: hints[field.name] ?? HINTS[field.name], required: field.isRequired, value, max: field.validationRules.maxLength };
  if (choices[field.name]) return { ...base, type: 'choice', options: choices[field.name] };
  if (GRADE_FIELDS.includes(field.name)) return { ...base, type: 'grade' };
  if (field.validationRules.pattern?.startsWith('^[0-9]{4}-')) return { ...base, type: 'date' };
  switch (field.type) {
    case 'string': return { ...base, type: base.max > 300 ? 'long' : 'text', inputmode: field.name === 'Lrn' ? 'numeric' : null };
    case 'int': return { ...base, type: 'whole' };
    case 'decimal': return { ...base, type: 'number' };
    case 'bool': return { ...base, type: 'yesno' };
    case 'choice': return { ...base, type: 'choice', options: field.options.map(o => [o.value, o.label]) };
    case 'reference': {
      if (['learner', 'enrolment'].includes(field.referenceType)) return learnerField(field, base, office, value);
      const options = (await labelFor(field.referenceType, year)).sort((a, b) => byName(a[1], b[1]));
      return { ...base, type: options.length > 25 ? 'pick' : 'choice', options };
    }
    case 'uuid': {
      const people = (await staff())?.toSorted((a, b) => teaches(b) - teaches(a) || byName(a.displayName, b.displayName));
      const left = people && value && !people.some(p => p.userId === value) ? await staffMember(value) : null;
      return people ? { ...base, type: 'choice', gone: left ? `${left.displayName}, who does not work here any more` : 'Somebody who is no longer on the staff list', people, options: people.map(p => [p.userId, `${p.displayName}, ${p.roles.join(', ') || 'no role'}`]) }
        : { ...base, type: 'choice', gone: 'Somebody your role cannot see by name', options: [], hint: 'Your role cannot see the list of staff, so nobody can be chosen here.' };
    }
    default: return { ...base, type: field.type };
  }
}

function blamed(problem, field, fields) {
  if (!(problem instanceof Refused) || problem.status !== 400) return problem;
  const named = problem.reasons.filter(r => fields.some(f => f.name.toLowerCase() === String(r.field ?? '').toLowerCase()));
  const loose = problem.reasons.filter(r => !named.includes(r)).map(r => r.text);
  if (loose.length) problem.reasons = [...named, { field, text: loose.join(' ') }];
  return problem;
}

/*
 * A form for one entry of a type, drawn from what the server says the type holds.
 * `fixed` is set without asking, `leaveOut` is not shown, `lockedAfter` cannot be changed once saved, `onlyLater`
 * is shown only then, `onlyWhen` only when what is stored says so, and `must` is needed here though the type can be saved without it.
 * What the server refuses without naming a box is said at the box `blame`. `agree` is a yes or no field that the
 * server asks for by its name, and what the person is asked then: { field, title, text, yes }.
 */
export async function editor({ type, id, fixed = {}, leaveOut = [], lockedAfter = [], onlyLater = [], onlyWhen = {}, must = [], values = {}, only, blame, agree, action, after, cancel, ...words }) {
  const [definition, existing] = await Promise.all([shape(type), id ? open(id) : null]);
  const notNow = Object.keys(onlyWhen).filter(name => !existing || !onlyWhen[name](existing.data));
  const hidden = [agree?.field, ...Object.keys(fixed), ...leaveOut, ...notNow, ...(id ? lockedAfter : onlyLater)];
  const fields = await Promise.all(definition.fields
    .filter(f => !hidden.includes(f.name) && (!only || only.includes(f.name)))
    .map(f => must.includes(f.name) ? { ...f, isRequired: true } : f)
    .map(f => toField(f, words, existing ? existing.data[f.name] : values[f.name])));
  // Choosing a person also fills in the name that is printed, unless one stands there already.
  let filled = '';
  let agreed = null;
  const nameFor = () => {
    for (const f of fields) {
      const printed = node.box(`${f.name}Name`);
      if (f.people && printed && ['', filled].includes(printed.value)) printed.value = filled = f.people.find(p => p.userId === node.box(f.name).value)?.displayName ?? '';
    }
  };
  const node = form({
    onedit: nameFor, fields, action: action ?? (id ? 'Save the change' : 'Save'), cancel, wide: true,
    async save(typed, key, touched) {
      try { return await store(typed, key, touched); } catch (problem) {
        if (agree && problem instanceof Refused && problem.status === 400 && problem.reasons.some(r => r.text.includes(agree.field))) {
          problem.question = { ...agree, accept: () => { agreed = JSON.stringify(typed); } };
          throw problem;
        }
        throw blame ? blamed(problem, blame, fields) : problem;
      }
    },
  });
  async function store(typed, key, touched) {
    if (id) {
      const data = { ...existing.data, ...fixed };
      for (const name of touched) if (name in typed) data[name] = typed[name]; else delete data[name];
      await change(type, id, data, existing.tag, key);
      return () => after(id, typed);
    }
    const made = await create(type, { ...typed, ...fixed, ...(agreed === JSON.stringify(typed) && { [agree.field]: true }) }, key);
    return () => after(made, typed);
  }
  return node;
}

export const panel = (title, node, note) => h('div.panel.open', { tabindex: '-1' }, h('h3', null, title), note && h('p.space-below.hint', null, note), node);
