import { call, get, json } from '../api.js';
import { done, fill, h, linkButton, message, table, top } from '../dom.js';
import { byTyping, keepFor, kept } from '../records.js';
import { byName, count, grade, monthName, sectionName, today, yearName } from '../words.js';
import { PRIVATE_FILE, saveFile } from '../files.js';
import { form as entryForm } from '../form.js';
import { lisPart } from './lis.js';
import { partButtons } from './parts.js';

// The blank stays on the office's own computer. It is kept here by the file a form asks for, so it is chosen once
// for a pile of learners and for the seven forms that stand in one file.
const blanks = new Map();
const WHOLE = 'school';
const FOR = { Learner: 'A learner', Section: 'A section', SchoolYear: 'The whole school', SectionOrSchoolYear: 'A section or the whole school' };
// The server refuses a section of another grade level but does not say beforehand which it takes.
const GRADES = { sf5k: [0, 0], 'sf5b-shs': [12, 12] };
const gradesOf = f => GRADES[f.id] ?? (f.id.endsWith('-shs') ? [11, 12] : isOurs(f) ? [0, 10] : [0, 12]);
const isOurs = f => f.medium === 'SchoolLayout';

const known = () => keepFor('forms', 15 * 60_000, async () => (await get('/api/schools/forms')).forms);

async function list(office) {
  const forms = [...await known()].sort((a, b) => a.form.localeCompare(b.form, 'en', { numeric: true }));
  const canFill = forms.filter(f => f.filledFrom);
  const cannot = forms.filter(f => !f.filledFrom);
  const chart = (props, rows) => table(props, [
    { label: 'Form', cell: f => [linkButton(f.form, () => office.go('forms', { form: f.id }), { 'data-form': f.id }), h('small', null, f.title)] },
    { label: 'One file for', cell: f => FOR[f.filledFrom] ?? f.filledFrom },
  ], rows);
  return [
    top('Official forms', 'The system fills the blank you got from DepEd. It checks the blank first and tells you what it leaves empty. Look at every filled form before you sign or send it.'),
    chart({ id: 'forms', caption: 'Blanks of DepEd' }, canFill.filter(f => !isOurs(f))),
    canFill.some(isOurs) && h('section.gap', { id: 'own-sheets' }, h('h3', null, 'Our own sheets, not official forms'),
      h('div.note.space-below', null, h('p', null, 'Nobody has found the official blanks of these for Kindergarten to Grade 10. These sheets ask for the same things and say on each page that they are not the official form. Ask your division office whether it takes them.')),
      chart({ id: 'our-forms' }, canFill.filter(isOurs))),
    cannot.length > 0 && h('details.space-above', { id: 'not-yet' }, h('summary', null, `${count(cannot.length, 'form')} the system cannot fill yet`), h('ul', null, cannot.map(f => h('li', null, f.title)))),
  ];
}

const months = year => year?.StartsOn && year.EndsOn ? Array.from({ length: 13 }, (_, i) => {
  const [y, m] = year.StartsOn.split('-').map(Number);
  return new Date(Date.UTC(y, m - 1 + i, 1)).toISOString().slice(0, 7);
}).filter(m => m <= year.EndsOn.slice(0, 7)).map(m => [m, monthName(m)]) : null;

async function needsOf(office, f) {
  const needs = new Set(f.needs);
  const fields = [];
  const all = await kept('section', { SchoolYear: office.year.id });
  if (needs.has('sectionId')) {
    const [from, to] = gradesOf(f);
    const sections = all.filter(s => s.GradeLevel >= from && s.GradeLevel <= to).sort((a, b) => a.GradeLevel - b.GradeLevel || byName(a.Name, b.Name)).map(s => [s.id, sectionName(s)]);
    fields.push({ name: 'sectionId', label: 'Section', type: 'choice', required: true, options: needs.has('schoolYear') ? [[WHOLE, 'The whole school'], ...sections] : sections });
  }
  if (needs.has('learnerId')) fields.push({ name: 'learnerId', label: 'Learner', type: 'pick', required: true, find: byTyping(office) });
  const own = months(office.year);
  const now = today().slice(0, 7);
  if (needs.has('month')) fields.push(own ? { name: 'month', label: 'Month', type: 'choice', required: true, options: own, value: own.some(m => m[0] === now) ? now : own[0][0] } : { name: 'month', label: 'Month', type: 'month', required: true });
  // Six grade levels stand on one copy of the summary.
  if (f.id === 'sf6') fields.push({ name: 'gradeLevel', label: 'Grade levels', type: 'choice', required: true, options: [['1', 'Grades 1 to 6'], ['7', 'Grades 7 to 12']], value: all.some(s => s.GradeLevel < 7) ? '1' : '7' });
  if (f.id === 'sf8') fields.push({ name: 'asOf', label: 'Count measurings up to', type: 'date', hint: 'Left empty, the latest of each learner counts.' });
  return fields;
}

async function one(office, id) {
  const back = h('p', null, linkButton('Back to all forms', () => office.go('forms'), { id: 'back' }));
  const f = (await known()).find(x => x.id === id);
  if (!f?.filledFrom) return [back, message('The system cannot fill this form yet', [])];
  if (!office.year) return [back, message('Add a school year first', [])];
  const ours = isOurs(f);
  const called = ours ? `${f.form} school sheet` : f.form;
  const extension = f.medium === 'OfficialDocument' ? '.docx' : '.xlsx';
  const result = h('div.space-above', { id: 'result' });
  const chosen = h('p.hint', { id: 'chosen' });
  const file = f.blankSha256 ?? id;
  const showBlank = () => fill(chosen, blanks.has(file) ? `Chosen: ${blanks.get(file).name}` : 'No file chosen yet.');
  const blank = h('input', { type: 'file', id: 'blank', accept: extension, onchange: e => { if (e.target.files[0]) blanks.set(file, e.target.files[0]); showBlank(); fill(result); } });
  showBlank();
  const query = ({ sectionId, ...values }) => {
    const section = sectionId !== WHOLE && sectionId;
    return new URLSearchParams({ ...values, ...(section && { sectionId: section }), ...(f.needs.includes('schoolYear') && !section && { schoolYear: office.year.StartYear }) });
  };
  const send = (action, values) => call('POST', `/api/schools/forms/${id}/${action}?${query(values)}`, { file: blanks.get(file), asks: true });

  const fields = await needsOf(office, f);
  const sections = fields.find(x => x.name === 'sectionId');
  if (sections && !sections.options.length) {
    const [from, to] = gradesOf(f);
    return [back, top(called, f.title), h('p.note', { id: 'no-section' }, `This form is for ${from === to ? grade(from) : `${grade(from)} to ${grade(to)}`}, and ${yearName(office.year.StartYear)} has no such section yet.`)];
  }

  const entry = entryForm({
    fields,
    action: 'Check it',
    onedit: () => fill(result),
    async save(values) {
      if (!ours && !blanks.has(file)) { fill(result, message('Choose the blank form first', [`Get it from ${f.blankFrom}`])); result.firstChild.focus(); return 'stay'; }
      const answer = await json(await send('check', values));
      return () => { fill(result, outcome(answer, () => download(values))); result.firstChild.focus(); };
    },
  });

  async function download(values) {
    const response = await send('fill', values);
    const kind = response.headers.get('Content-Type')?.includes('zip') ? '.zip' : extension;
    await saveFile(response, `${called.replaceAll(' ', '-')}-${yearName(office.year.StartYear)}${kind}`);
  }

  function outcome(answer, onfill) {
    // A reason that stands beside its empty part below is not said twice.
    const reasons = new Set(answer.leftBlank.map(p => p.why));
    const notes = [...answer.notes.filter(n => !reasons.has(n)), answer.printNote].filter(Boolean);
    const told = h('div');
    const go = h('button.main', { type: 'button', id: 'download', async onclick() {
      go.disabled = true;
      try {
        await onfill();
        fill(told, done(`${called} is in your downloads. Look at it before you sign it. ${PRIVATE_FILE}`));
      } catch (problem) {
        if (!problem.reasons) throw problem;
        fill(told, message('The form was not filled', problem.reasons.map(r => r.text)));
      }
      go.disabled = false;
      told.firstChild.focus();
    } }, answer.copies > 1 ? `Fill and download ${answer.copies} copies` : 'Fill and download');
    return h('div.stacked', { tabindex: '-1' },
      answer.problems.length > 0 && h('div.note.bad', { id: 'problems' }, h('b', null, `${count(answer.problems.length, 'place')} to look at in the filled form`), h('ul', null, together(answer.problems, p => p.message).map(([said, places]) => h('li', null, `${said} `, h('small', null, placesOf(places)))))),
      answer.changed.length > 0 && h('div.note', { id: 'changed' }, h('b', null, 'Not as on the official form'), h('ul', null, together(answer.changed, c => c.reason).map(([reason, places]) => h('li', null, `${reason} `, h('small', null, places.map(placeOf).join('; ')))))),
      notes.length > 0 && h('div.note', { id: 'notes' }, notes.map(n => h('p', null, n))),
      table({ id: 'left-blank', caption: 'What stays empty because the system does not have it', empty: 'Everything the system can fill is there.' }, [
        { label: 'Why', cell: ([why]) => why },
        { label: 'Parts', cell: ([, parts]) => h('ul.plain', null, parts.map(p => h('li', null, p.blank < p.of ? `${partName(p.part)}, ${p.blank} of ${p.of}` : partName(p.part)))) },
      ], together(answer.leftBlank, p => p.why)),
      answer.leftOpen.length > 0 && h('details', null, h('summary', null, ours ? 'What is not known about the official form' : `${count(answer.leftOpen.length, 'place')} to fill in by hand`), h('ul', null, answer.leftOpen.map(p => h('li', null, [placeOf(p), p.reason].filter(Boolean).join(': '))))),
      h('div.actions', null, go), told);
  }

  return [
    back, top(called, f.title),
    ours ? h('div.note.space-below', { id: 'not-official' }, h('p', null, h('b', null, 'This is a sheet of our own. It is not the official form.')), h('p', null, 'Each page says so. You need no file from DepEd for it. Ask your division office whether it takes this sheet before you hand it in.')) : [
      h('div.note.space-below', null, h('p', null, f.drawnFor), f.source.status === 'Assumption' && h('p', null, 'How the boxes are read is our own reading of the blank. No official text confirmed it.')),
      h('div.space-below', null, h('label', { for: 'blank' }, `The empty form from DepEd, ${extension === '.docx' ? 'a' : 'an'} ${extension} file`), blank, chosen,
        h('p.hint', null, 'Get it from ', h('a', { href: f.blankFrom, rel: 'noreferrer', target: '_blank' }, new URL(f.blankFrom).host), '. It is read here only to fill it in. A copy that was opened and saved is refused.')),
    ],
    entry, result,
  ];
}

const placeOf = ({ range, sheet }) => [range, sheet?.trim() && `on ${sheet.trim()}`].filter(Boolean).join(' ');
const placesOf = places => places.map(p => [p.at ? `${p.at} on ${p.sheet.trim()}` : partName(p.path), p.copy && `copy ${p.copy}`].filter(Boolean).join(', ')).join('; ');
const together = (list, said) => [...list.reduce((all, x) => all.set(said(x), [...all.get(said(x)) ?? [], x]), new Map())];

const PARTS = [{ id: 'fill', label: 'Fill a form', draw: list }, { id: 'lis', label: 'Check for the LIS', draw: lisPart }];

async function parted(office, more) {
  if (!office.year) return list(office);
  const open = PARTS.find(p => p.id === more.part) ?? PARTS[0];
  return [partButtons(office, 'forms', PARTS, open), await open.draw(office, more)];
}

const SHORT = { lrn: 'LRN', shs: 'senior high', id: 'ID' };
const partName = part => part.split('.').map(w => w.replace(/([a-z])([A-Z])/g, (_, a, b) => `${a} ${b.toLowerCase()}`).replace(/^grade(\d+)$/, 'Grade $1').replace(/\b(lrn|shs|id)\b/g, x => SHORT[x])).join(', ').replace(/^./, c => c.toUpperCase());

export const forms = { id: 'forms', label: 'Official forms', shows: me => me.can('fill_official_forms'), draw: (office, more) => more.form ? one(office, more.form) : parted(office, more) };
