import { call, get, json } from '../api.js';
import { done, fill, h, linkButton, message, table, top } from '../dom.js';
import { byTyping, keepFor, kept } from '../records.js';
import { byName, count, monthName, sectionName, today, yearName } from '../words.js';
import { form as entryForm } from '../form.js';
import { lisPart } from './lis.js';
import { partButtons } from './parts.js';

// The blank stays on the office's own computer. It is kept here so it is chosen once for a pile of learners.
const blanks = new Map();
const PROBLEMS = {
  TooLong: 'Too long, so its end is cut off', DoesNotFit: 'Too wide to show all of it in print', NoPlace: 'No box for this value, so nothing is written',
  TooManyItems: 'More items than the form has places for', MissingPath: 'The system has nothing for this box', WrongShape: 'The system could not write this box', NotANumber: 'Not a number, so it is not in the total',
};

const known = () => keepFor('forms', 15 * 60_000, async () => (await get('/api/schools/forms')).forms);

async function list(office) {
  const forms = await known();
  const canFill = forms.filter(f => f.filledFrom);
  const cannot = forms.filter(f => !f.filledFrom);
  return [
    top('Official forms', 'The system fills the blank you got from DepEd. It checks the blank first and tells you what it leaves empty. Look at every filled form before you sign or send it.'),
    table({ id: 'forms' }, [
      { label: 'Form', cell: f => [linkButton(f.form, () => office.go('forms', { form: f.id }), { 'data-form': f.id }), h('small', null, f.title)] },
      { label: 'One file for', cell: f => ({ Learner: 'A learner', Section: 'A section', SchoolYear: 'The whole school' })[f.filledFrom] ?? f.filledFrom },
    ], canFill),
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
  if (needs.has('sectionId')) fields.push({ name: 'sectionId', label: 'Section', type: 'choice', required: true, options: (await kept('section', { SchoolYear: office.year.id })).sort((a, b) => a.GradeLevel - b.GradeLevel || byName(a.Name, b.Name)).map(s => [s.id, sectionName(s)]) });
  if (needs.has('learnerId')) fields.push({ name: 'learnerId', label: 'Learner', type: 'pick', required: true, find: byTyping(office) });
  const own = months(office.year);
  const now = today().slice(0, 7);
  if (needs.has('month')) fields.push(own ? { name: 'month', label: 'Month', type: 'choice', required: true, options: own, value: own.some(m => m[0] === now) ? now : own[0][0] } : { name: 'month', label: 'Month', type: 'month', required: true });
  if (f.id === 'sf8') fields.push({ name: 'asOf', label: 'Count measurings up to', type: 'date', hint: 'Left empty, the latest of each learner counts.' });
  return fields;
}

async function one(office, id) {
  const back = h('p', null, linkButton('Back to all forms', () => office.go('forms'), { id: 'back' }));
  const f = (await known()).find(x => x.id === id);
  if (!f?.filledFrom) return [back, message('The system cannot fill this form yet', [])];
  if (!office.year) return [back, message('Add a school year first', [])];
  const result = h('div.space-above', { id: 'result' });
  const chosen = h('p.hint', { id: 'chosen' });
  const showBlank = () => fill(chosen, blanks.has(id) ? `Chosen: ${blanks.get(id).name}` : 'No file chosen yet.');
  const blank = h('input', { type: 'file', id: 'blank', accept: '.xlsx', onchange: e => { if (e.target.files[0]) blanks.set(id, e.target.files[0]); showBlank(); fill(result); } });
  showBlank();
  const query = values => new URLSearchParams({ ...values, ...(f.needs.includes('schoolYear') && { schoolYear: office.year.StartYear }) });
  const send = (action, values) => call('POST', `/api/schools/forms/${id}/${action}?${query(values)}`, { file: blanks.get(id), asks: true });

  const entry = entryForm({
    fields: await needsOf(office, f),
    action: 'Check it',
    onedit: () => fill(result),
    async save(values) {
      if (!blanks.has(id)) { fill(result, message('Choose the blank form first', [`Get it from ${f.blankFrom}`])); result.firstChild.focus(); return 'stay'; }
      const answer = await json(await send('check', values));
      return () => { fill(result, outcome(answer, () => download(values))); result.firstChild.focus(); };
    },
  });

  async function download(values) {
    const response = await send('fill', values);
    const bytes = await response.blob();
    const url = URL.createObjectURL(bytes);
    const kind = bytes.type.includes('zip') ? 'zip' : 'xlsx';
    // Without the learner's name, since the file name stays in the list of downloads.
    const link = h('a', { href: url, download: `${f.form}-${yearName(office.year.StartYear)}.${kind}` });
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
  }

  function outcome(answer, onfill) {
    const told = h('div');
    const go = h('button.main', { type: 'button', id: 'download', async onclick() {
      go.disabled = true;
      try {
        await onfill();
        fill(told, done(`${f.form} is in your downloads. Look at it before you sign it. It holds private records, so keep it only where your school keeps such files.`));
      } catch (problem) {
        if (!problem.reasons) throw problem;
        fill(told, message('The form was not filled', problem.reasons.map(r => r.text)));
      }
      go.disabled = false;
      told.firstChild.focus();
    } }, answer.copies > 1 ? `Fill and download ${answer.copies} copies` : 'Fill and download');
    return h('div.stacked', { tabindex: '-1' },
      answer.problems.length > 0 && h('div.note.bad', { id: 'problems' }, h('b', null, `${count(answer.problems.length, 'place')} to look at in the filled form`), h('ul', null, answer.problems.map(p => h('li', null, `${PROBLEMS[p.kind] ?? p.kind}: ${p.at} on the sheet ${p.sheet.trim()}`)))),
      answer.notes.length > 0 && h('div.note', { id: 'notes' }, answer.notes.map(n => h('p', null, n))),
      table({ id: 'left-blank', caption: 'What stays empty because the system does not have it', empty: 'Everything the system can fill is there.' }, [
        { label: 'Part', cell: p => partName(p.part) }, { label: 'Empty boxes', num: true, cell: p => `${p.blank} of ${p.of}` }, { label: 'Why', cell: p => p.why },
      ], answer.leftBlank),
      answer.leftOpen.length > 0 && h('details', null, h('summary', null, `${count(answer.leftOpen.length, 'place')} to fill in by hand`), h('ul', null, answer.leftOpen.map(p => h('li', null, `${p.range} on ${p.sheet.trim()}: ${p.reason}`)))),
      h('div.actions', null, go), told);
  }

  return [
    back, top(f.form, f.title),
    h('div.note.space-below', null, h('p', null, f.drawnFor), f.source.status === 'Assumption' && h('p', null, 'How the boxes are read is our own reading of the blank. No official text confirmed it.')),
    h('div.space-below', null, h('label', { for: 'blank' }, 'The empty form from DepEd, an .xlsx file'), blank, chosen,
      h('p.hint', null, 'Get it from ', h('a', { href: f.blankFrom, rel: 'noreferrer', target: '_blank' }, new URL(f.blankFrom).host), '. It is read here only to fill it in.')),
    entry, result,
  ];
}

const PARTS = [{ id: 'fill', label: 'Fill a form', draw: list }, { id: 'lis', label: 'Check for the LIS', draw: lisPart }];

async function parted(office, more) {
  if (!office.year) return list(office);
  const open = PARTS.find(p => p.id === more.part) ?? PARTS[0];
  return [partButtons(office, 'forms', PARTS, open), await open.draw(office, more)];
}

const partName = part => part.split('.').map(w => w.replace(/([a-z])([A-Z])/g, (_, a, b) => `${a} ${b.toLowerCase()}`)).join(', ').replace(/^./, c => c.toUpperCase());

export const forms = { id: 'forms', label: 'Official forms', shows: me => me.can('fill_official_forms'), draw: (office, more) => more.form ? one(office, more.form) : parted(office, more) };
