import { Refused } from './api.js';
import { $, button, fill, h, message, select } from './dom.js';
import { once } from './once.js';
import { forgetEverything } from './records.js';
import { GRADES, oddDay, ownNames, readNumber, readPesos, recordCode, shortDate } from './words.js';
import { changed, settled } from './work.js';

let made = 0;
// Days a person said are right, so a pile of receipts of one day is asked about once.
const sureDays = new Set();

/*
 * A form that keeps what was typed when a save fails. A field is
 * { name, label, type, value, options, required, hint, max } with type text, long, date, month, money, number, whole, grade, choice, yesno, pick or password.
 * A `pick` with `find(text)` asks that for its choices, [id, text], while a person types.
 * A date with `within`, a school year, asks before it takes a day after today or outside that year. A field
 * with `odd(value)` asks when that gives a reason, and `sure(values)` gives what is asked before every save.
 * `save(values, key, touched)` gets money as a number of pesos, and the names of the boxes the person changed.
 * It may return what to do once the form is settled, or 'stay' to keep the form open without a complaint.
 * `cancel(unsure)` is told when an answer was lost, so the place can show what the server has.
 */
export function form({ fields, action, save, cancel, wide, check, onedit, sure }) {
  const name = `form-${++made}`;
  const shown = fields.filter(Boolean).map(f => f.options || f.find ? { ...f, options: options(f) } : f);
  const boxes = new Map(shown.map(f => [f.name, control(f, `${name}-${f.name}`)]));
  const trouble = h('div.all');
  let answered = null;
  const go = h('button.main', { type: 'submit' }, typeof action === 'string' ? action : action({}));
  const values = () => Object.fromEntries(shown.map(f => [f.name, boxes.get(f.name).value]));
  const first = values();
  const touched = () => new Set(shown.map(f => f.name).filter(name => boxes.get(name).value !== first[name]));
  const send = once(({ read, names }, key) => save(read, key, names));

  const mark = (field, text) => {
    const box = boxes.get(field);
    const note = node.querySelector(`#${box.id}-error`);
    note.textContent = text ?? '';
    note.hidden = !text;
    if (text) { box.setAttribute('aria-invalid', 'true'); box.setAttribute('aria-describedby', `${box.id}-error`); } else box.removeAttribute('aria-invalid');
  };

  const refuse = (title, problems) => {
    const loose = [];
    let first = null;
    for (const p of problems) {
      const field = shown.find(f => f.name.toLowerCase() === String(p.field ?? '').toLowerCase());
      if (!field) { loose.push(p.text); continue; }
      mark(field.name, plainer(field, p.text));
      first ??= boxes.get(field.name);
    }
    const box = message(title, loose.length || !first ? loose : ['Look at the boxes marked in red.']);
    trouble.replaceChildren(box);
    (first ?? box).focus();
  };

  // One question for everything that looks mistyped. The answer holds for these values only.
  function asksFirst(read) {
    const asked = JSON.stringify(read);
    if (answered === asked) return false;
    const odd = shown.map(f => ({ f, why: oddity(f, read[f.name]) })).filter(x => x.why);
    const last = sure?.(read);
    if (!odd.length && !last) return false;
    const yes = () => {
      answered = asked;
      for (const { f } of odd) if (f.within) sureDays.add(read[f.name]);
      node.requestSubmit();
    };
    const back = () => { trouble.replaceChildren(); (odd.length ? boxes.get(odd[0].f.name) : go).focus(); };
    const names = odd.map(({ f }) => shownAs(f, read[f.name]));
    const box = message([...names.map(name => `Is ${name} right?`), last?.title].filter(Boolean).join(' '), [],
      h('p', null, [...new Set(odd.map(x => x.why))].join(' ')), last && h('p', null, last.text),
      h('p.actions.space-above', null, button(odd.length ? 'Change it' : 'Go back', back),
        button(last ? last.yes : names.length === 1 ? `Yes, ${names[0]} is right` : 'Yes, they are right', yes, { 'data-sure': true })));
    trouble.replaceChildren(box);
    box.focus();
    return true;
  }

  // The server would do it, and first wants to hear that the person knows what it does.
  function askAgain({ title, text, yes, accept }) {
    const box = message(title, [], h('p', null, text), h('p.actions.space-above', null,
      button('Go back', () => { trouble.replaceChildren(); go.focus(); }), button(yes, () => { accept(); node.requestSubmit(); }, { 'data-sure': true })));
    trouble.replaceChildren(box);
    box.focus();
  }

  async function submit(e) {
    e.preventDefault();
    if (go.disabled) return;
    trouble.replaceChildren();
    shown.forEach(f => mark(f.name, null));
    const names = touched();
    const { read, problems } = readAll(shown, values(), check, names);
    if (problems.length) { refuse('Not saved yet', problems); return; }
    if (asksFirst(read)) return;
    go.disabled = true;
    node.classList.add('busy');
    let next = null;
    let late = false;
    try {
      ({ answer: next, late } = await send({ read, names }));
      if (next === 'stay') return;
      settled(name);
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      if (problem.question) askAgain(problem.question); else refuse(problem.title ?? 'Not saved', problem.reasons);
      return;
    } finally {
      go.disabled = false;
      node.classList.remove('busy');
    }
    if (typeof next !== 'function') return;
    try {
      await next();
      if (late) (document.querySelector('.done:focus') ?? $('last')).after(h('p.note.space-above', { role: 'status' }, 'It was saved the first time you pressed. What you changed after that is not in it.'));
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      trouble.replaceChildren(message('It is saved, but the page could not be shown again', problem.reasons.map(r => r.text)));
    }
  }

  const node = h(wide ? 'form.entry.wide-form' : 'form.entry', {
    method: 'post', novalidate: true, onsubmit: submit,
    oninput: e => { changed(name); if (e.target.dataset.field) mark(e.target.dataset.field, null); if (typeof action === 'function') go.textContent = action(values()); onedit?.(values()); },
  }, shown.map(f => around(f, boxes.get(f.name))), trouble,
  h('div.all.actions', null, go, cancel && button('Cancel', () => { settled(name); if (send.unsure()) forgetEverything(); cancel(send.unsure()); })));
  node.box = field => boxes.get(field);
  return node;
}

// The general checks of the server name a rule. The hint of the box says the same in plain words.
const plainer = (field, text) => /\(rule '\w+'\)/.test(text) ? `This is not written the right way. ${field.hint ?? ''}` : text.replace(`${field.label}: `, '');

function around(f, box) {
  const notes = [f.type === 'pick' && h('datalist', { id: `${box.id}-list` }, f.options.map(([, text]) => h('option', { value: text }))), h('p.error', { id: `${box.id}-error`, hidden: true }), f.hint && h('p.hint', null, f.hint)];
  return h({ long: 'div.all', pick: 'div.two-wide' }[f.type] ?? 'div', null, h('label', { for: box.id }, f.label, !f.required && f.type !== 'password' && h('span.optional', null, ' (if any)')), box, notes);
}

/*
 * No two choices read the same, since a person can only choose by what is read. A stored value that is no
 * longer among the choices stays one of them: a box that showed nothing there would lose it on the next save.
 */
function options(f) {
  const rows = (f.options ?? []).map(([id, text]) => ({ id, text }));
  const names = ownNames(rows, r => String(r.text));
  const all = rows.map(r => [r.id, names.get(r.id)]);
  if (f.value == null || f.value === '' || all.some(o => String(o[0]) === String(f.value))) return all;
  return [...all, [f.value, f.gone ?? 'Chosen before, and no longer on this list']];
}

const oddity = (f, value) => value === undefined ? '' : f.within ? !sureDays.has(value) && oddDay(value, f.within) : f.odd?.(value);
const shownAs = (f, value) => f.type === 'date' ? shortDate(value) : `${value}${f.unit ? ` ${f.unit}` : ''}`;

const YES_NO = [['', 'Choose'], ['yes', 'Yes'], ['no', 'No']];

function control(f, id) {
  const more = { id, autocomplete: f.autocomplete ?? 'off', 'data-field': f.name };
  const value = f.value ?? '';
  switch (f.type) {
    case 'long': return h('textarea', { ...more, value, maxlength: f.max });
    case 'date': case 'month': case 'password': return h('input', { ...more, type: f.type, value });
    case 'money': return h('input', { ...more, value: value === '' ? '' : Number(value).toFixed(2), inputmode: 'decimal' });
    case 'number': case 'whole': return h('input', { ...more, value, inputmode: f.type === 'whole' ? 'numeric' : 'decimal' });
    case 'grade': return select([['', 'Choose'], ...GRADES], String(value), more);
    case 'yesno': return select(YES_NO, value === '' ? '' : value ? 'yes' : 'no', more);
    case 'pick': return h('input', { ...more, value: f.options.find(o => o[0] === value)?.[1] ?? '', list: `${id}-list`, placeholder: 'Type to search', oninput: f.find && looker(f, id) });
    case 'choice': return select(f.required && f.options.length === 1 ? f.options : [['', 'Choose'], ...f.options], f.required && f.options.length === 1 ? f.options[0][0] : value, more);
    default: return h('input', { ...more, value, maxlength: f.max, inputmode: f.inputmode });
  }
}

// What was found before stays a choice. A text that two of them share gets the code of the record added.
function looker(f, id) {
  let waiting;
  return ({ target }) => {
    clearTimeout(waiting);
    const text = target.value.trim();
    if (text.length < 2 || f.options.some(o => o[1] === text)) return;
    waiting = setTimeout(async () => {
      let found;
      try { found = await f.find(text); } catch (problem) { if (problem instanceof Refused) return; throw problem; }
      for (const [value, name] of found) if (!f.options.some(o => o[0] === value)) f.options.push([value, f.options.some(o => o[1] === name) ? `${name} (${recordCode(value)})` : name]);
      if (target.value.trim() === text) fill($(`${id}-list`), found.map(([value]) => h('option', { value: f.options.find(o => o[0] === value)[1] })));
    }, 250);
  };
}

const READ = {
  money: t => readPesos(t) ?? { problem: 'Type an amount such as 2000 or 2,000.50.' },
  number: t => readNumber(t) ?? { problem: 'Type a number such as 35 or 35.5.' },
  whole: t => /^\d{1,9}$/.test(t) ? Number(t) : { problem: 'Type a whole number.' },
  grade: Number,
  yesno: t => t === 'yes',
  pick: (t, f) => f.options.find(o => o[1] === t)?.[0] ?? { problem: 'Choose one from the list that opens as you type.' },
};

// Only what a person can be told before sending. The server decides everything else.
function readAll(fields, typed, check, touched) {
  const problems = [];
  const read = {};
  for (const f of fields) {
    if (f.value != null && f.value !== '' && !touched.has(f.name) && f.type !== 'password') { read[f.name] = f.value; continue; }
    const text = f.type === 'password' ? typed[f.name] : typed[f.name].trim();
    if (text === '') {
      if (f.required) problems.push({ field: f.name, text: `${f.label} is needed.` });
      continue;
    }
    const value = READ[f.type] ? READ[f.type](text, f) : text;
    if (value?.problem) problems.push({ field: f.name, text: value.problem }); else read[f.name] = value;
  }
  if (!problems.length && check) problems.push(...check(read));
  return { read, problems };
}
