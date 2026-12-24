import { Refused, newId } from './api.js';
import { button, h, message, select } from './dom.js';
import { GRADES, readNumber, readPesos } from './words.js';
import { changed, settled } from './work.js';

let made = 0;

/*
 * A form that keeps what was typed when a save fails. A field is
 * { name, label, type, value, options, required, hint, max } with type text, long, date, month, money, number, whole, grade, choice, yesno, pick or password.
 * `save(values, key)` gets money as a number of pesos. It may return what to do once the form is settled,
 * or 'stay' to keep the form open without a complaint. The key stays the same until a save works, so
 * pressing the button again after a lost answer does not save twice.
 */
export function form({ fields, action, save, cancel, wide, check, onedit }) {
  const name = `form-${++made}`;
  const shown = fields.filter(Boolean);
  let key = newId();
  const boxes = new Map(shown.map(f => [f.name, control(f, `${name}-${f.name}`)]));
  const trouble = h('div.all');
  const go = h('button.main', { type: 'submit' }, typeof action === 'string' ? action : action({}));
  const values = () => Object.fromEntries(shown.map(f => [f.name, boxes.get(f.name).value]));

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

  async function submit(e) {
    e.preventDefault();
    if (go.disabled) return;
    trouble.replaceChildren();
    shown.forEach(f => mark(f.name, null));
    const { read, problems } = readAll(shown, values(), check);
    if (problems.length) { refuse('Not saved yet', problems); return; }
    go.disabled = true;
    node.classList.add('busy');
    let next = null;
    try {
      next = await save(read, key);
      if (next === 'stay') return;
      settled(name);
      key = newId();
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      if (problem.status > 0 && problem.status < 500) key = newId();
      refuse('Not saved', problem.reasons);
      return;
    } finally {
      go.disabled = false;
      node.classList.remove('busy');
    }
    if (typeof next !== 'function') return;
    try {
      await next();
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      trouble.replaceChildren(message('It is saved, but the page could not be shown again', problem.reasons.map(r => r.text)));
    }
  }

  const node = h(wide ? 'form.entry.wide-form' : 'form.entry', {
    method: 'post', novalidate: true, onsubmit: submit,
    oninput: e => { changed(name); if (e.target.dataset.field) mark(e.target.dataset.field, null); if (typeof action === 'function') go.textContent = action(values()); onedit?.(values()); },
  }, shown.map(f => around(f, boxes.get(f.name))), trouble,
  h('div.all.actions', null, go, cancel && button('Cancel', () => { settled(name); cancel(); })));
  node.box = field => boxes.get(field);
  return node;
}

// The general checks of the server name a rule. The hint of the box says the same in plain words.
const plainer = (field, text) => /\(rule '\w+'\)/.test(text) ? `This is not written the right way. ${field.hint ?? ''}` : text.replace(`${field.label}: `, '');

function around(f, box) {
  const notes = [f.type === 'pick' && h('datalist', { id: `${box.id}-list` }, f.options.map(([, text]) => h('option', { value: text }))), h('p.error', { id: `${box.id}-error`, hidden: true }), f.hint && h('p.hint', null, f.hint)];
  return h({ long: 'div.all', pick: 'div.two-wide' }[f.type] ?? 'div', null, h('label', { for: box.id }, f.label, !f.required && f.type !== 'password' && h('span.optional', null, ' (if any)')), box, notes);
}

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
    case 'pick': return h('input', { ...more, value: f.options.find(o => o[0] === value)?.[1] ?? '', list: `${id}-list`, placeholder: 'Type to search' });
    case 'choice': return select(f.required && f.options.length === 1 ? f.options : [['', 'Choose'], ...f.options], f.required && f.options.length === 1 ? f.options[0][0] : value, more);
    default: return h('input', { ...more, value, maxlength: f.max, inputmode: f.inputmode });
  }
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
function readAll(fields, typed, check) {
  const problems = [];
  const read = {};
  for (const f of fields) {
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
