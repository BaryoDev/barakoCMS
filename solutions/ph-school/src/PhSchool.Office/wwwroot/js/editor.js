import { Refused, get } from './api.js';
import { h } from './dom.js';
import { form } from './form.js';
import { change, create, kept, learners, nameOf, open, shape } from './records.js';
import { byName, grade, spaced, yearName } from './words.js';

const LABELS = {
  Lrn: 'LRN', NameExtension: 'Name extension', AdviserName: 'Name of the adviser, as printed', TeacherName: 'Name of the teacher, as printed',
  AgeCutOff: 'Day on which ages are counted', EnrolmentOpensOn: 'First day of enrolment', StartsOn: 'First day', EndsOn: 'Last day', StartYear: 'Year it starts in',
  WithdrawnSubsidyDueDays: 'Days to pay a withdrawn subsidy', WithdrawnSubsidyDueOn: 'Or one date for it', SchoolId: 'School ID', Code: 'Short code',
  Blocks: 'Stops the step while it is missing', FromGrade: 'From grade level', ToGrade: 'To grade level', Origin: 'Only for', Remainder: 'Odd centavos go to',
  DownPaymentOn: 'Down payment is due on', DueOn: 'Due on', Program: 'Short code of the programme', Capacity: 'Seats', Yes: 'Yes or no', On: 'Date', Text: 'Words',
  SourceStatus: 'How sure the school is', SourceTitle: 'Where it was read', SourceParagraph: 'Paragraph', SourceUrl: 'Address of the text',
  WhoWasTold: 'Who was told', AmountBroughtIn: 'Amount it brought in', BilledThere: 'Billed at the other school', OtherSchoolId: 'School ID of the other school',
  LastSchoolYear: 'Year its last school year started', DocumentsCompleteOn: 'Papers complete on',
};
const HINTS = {
  Lrn: '12 digits. Leave it empty until DepEd issues one.', NameExtension: 'Such as Jr. or III.', StartYear: 'For 2027-2028, type 2027.',
  Capacity: 'Without it the system cannot tell when the section is full.', WithdrawnSubsidyDueDays: 'Fill in one of the two, or neither.', HealthNotes: 'Only the registrar sees this.',
  Remainder: 'When the fees do not split evenly.', AgeCutOff: 'DepEd sets it for each school year. Type the date of your year.',
  Blocks: 'Yes means the learner waits. No means the paper is only reported as missing.', Program: 'The same code everywhere, such as sample-voucher.',
  DocumentsCompleteOn: 'The days a programme takes to pay are counted from here.',
};
const GRADE_FIELDS = ['GradeLevel', 'FromGrade', 'ToGrade'];

const labelFor = async (type, year) => {
  const inYear = where => kept(where, year ? { SchoolYear: year } : {});
  switch (type) {
    case 'school-year': return (await kept(type)).map(y => [y.id, yearName(y.StartYear)]);
    case 'section': return (await inYear(type)).map(s => [s.id, sectionName(s)]);
    case 'subject': return (await kept(type)).map(s => [s.id, s.Name]);
    case 'learner': return (await learners()).list.map(l => [l.id, pickName(l)]);
    case 'enrolment': {
      const { byId } = await learners();
      return (await inYear(type)).filter(e => e.state !== 'Cancelled').map(e => [e.id, `${pickName(byId.get(e.Learner))}, ${grade(e.GradeLevel)}`]);
    }
    case 'voucher-programme': case 'payment-plan': return (await inYear(type)).map(p => [p.id, p.Name]);
    case 'billing-statement': return (await inYear(type)).map(b => [b.id, b.Number]);
    default: return (await kept(type)).map(e => [e.id, e.Name ?? e.Title ?? e.Code ?? e.id]);
  }
};

export const sectionName = s => s ? `${grade(s.GradeLevel)} ${s.Name}` : 'No section';
// Two learners can have the same name, so the last digits of the LRN tell them apart where it may be seen.
const pickName = l => l ? `${nameOf(l)}${l.Lrn ? ` (LRN ends in ${l.Lrn.slice(-4)})` : ''}` : 'Unknown learner';

async function staff() {
  try {
    return (await get('/api/schools/staff')).items.map(p => [p.userId, `${p.displayName}, ${p.roles.join(', ')}`]);
  } catch (problem) {
    if (problem instanceof Refused && problem.status === 404) return null;
    throw problem;
  }
}

async function toField(field, { year, labels = {}, hints = {} }, value) {
  const base = { name: field.name, label: labels[field.name] ?? LABELS[field.name] ?? spaced(field.name), hint: hints[field.name] ?? HINTS[field.name], required: field.isRequired, value, max: field.validationRules.maxLength };
  if (GRADE_FIELDS.includes(field.name)) return { ...base, type: 'grade' };
  if (field.validationRules.pattern?.startsWith('^[0-9]{4}-')) return { ...base, type: 'date' };
  switch (field.type) {
    case 'string': return { ...base, type: base.max > 300 ? 'long' : 'text', inputmode: field.name === 'Lrn' ? 'numeric' : null };
    case 'int': return { ...base, type: 'whole' };
    case 'decimal': return { ...base, type: 'number' };
    case 'bool': return { ...base, type: 'yesno' };
    case 'choice': return { ...base, type: 'choice', options: field.options.map(o => [o.value, o.label]) };
    case 'reference': {
      const options = (await labelFor(field.referenceType, year)).sort((a, b) => byName(a[1], b[1]));
      return { ...base, type: options.length > 25 ? 'pick' : 'choice', options };
    }
    case 'uuid': {
      const people = await staff();
      return people ? { ...base, type: 'choice', options: people }
        : { ...base, type: 'choice', options: [], hint: 'The list of staff is not in this version yet, so nobody can be chosen here.' };
    }
    default: return { ...base, type: field.type };
  }
}

/*
 * A form for one entry of a type, drawn from what the server says the type holds.
 * `fixed` is set without asking, `leaveOut` is not shown, and `lockedAfter` cannot be changed once saved.
 */
export async function editor({ type, id, fixed = {}, leaveOut = [], lockedAfter = [], values = {}, only, action, after, cancel, ...words }) {
  const [definition, existing] = await Promise.all([shape(type), id ? open(id) : null]);
  const hidden = [...Object.keys(fixed), ...leaveOut, ...(id ? lockedAfter : [])];
  const fields = await Promise.all(definition.fields
    .filter(f => !hidden.includes(f.name) && (!only || only.includes(f.name)))
    .map(f => toField(f, words, existing ? existing.data[f.name] : values[f.name])));
  return form({
    fields, action: action ?? (id ? 'Save the change' : 'Save'), cancel, wide: true,
    async save(typed, key) {
      if (id) {
        const data = { ...existing.data };
        for (const f of fields) if (f.name in typed) data[f.name] = typed[f.name]; else delete data[f.name];
        await change(type, id, data, existing.tag, key);
        return () => after(id, typed);
      }
      const made = await create(type, { ...typed, ...fixed }, key);
      return () => after(made, typed);
    },
  });
}

export const panel = (title, node, note) => h('div.panel.open', null, h('h3', null, title), note && h('p.space-below.hint', null, note), node);
