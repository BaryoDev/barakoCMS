// The page keeps the state and draws it. Every rule and every peso is worked out by the C# methods in `rules`.
{
  const $ = id => document.getElementById(id);
  const status = window.STATUS;
  const TABS = [
    ['home', 'Class sheet'], ['learners', 'Learners'], ['tuition', 'Tuition'], ['attendance', 'Attendance'],
    ['class-record', 'Class record'], ['report-card', 'Report card'], ['forms', 'School forms'], ['vouchers', 'Voucher check'],
    ['real', 'The real system'], ['needs', 'What I need'],
  ];
  const NO_RULES_NEEDED = ['real', 'needs'];
  const BLANK = { lastName: '', firstName: '', middleName: '', sex: null, birthDate: '', lrn: '', plan: 'Monthly', hasSibling: false, hasVoucher: false, documents: ['BIRTH', 'CARD'] };
  const UNPAID_VOUCHER = 'An unpaid voucher never holds back enrolment, exams or the report card (RA 12327, section 14a). There is no setting to turn that on.';

  // File name, title, one line, and what the picture shows.
  const PICTURES = [
    ['enrolment', 'Enrolment', 'Who is enrolled, who is not yet, and how many seats are left.', 'The list of the ten enrolled learners of Grade 7 Sampaguita.'],
    ['learner', 'A learner\'s page', 'Details, parents, papers and this year\'s enrolment in one place.', 'The page of the made-up learner Andoy Bakya, with his details and his enrolment in Grade 7 Sampaguita.'],
    ['payments', 'Payments', 'What the family owes, apart from what the voucher program owes.', 'The account of Andoy Bakya, with what the family owes, what falls due and each entry.'],
    ['balances', 'Balances', 'What each family still owes, and for how long.', 'What the families owe together, and a list by learner with the days past the due date.'],
    ['attendance', 'Attendance', 'The adviser marks who is absent or late, and the rest with one button.', 'The class list for one day, with Present, Absent and Late for each learner.'],
    ['scores', 'Scores', 'The teacher types raw scores. The grade is never typed.', 'The Mathematics class of the first term, with a box for each score of each learner.'],
    ['term-grades', 'Term grades, with the steps', 'Each grade opens up to show how it was worked out. Some rules behind it are not confirmed yet.', 'The first term grades in Mathematics, with the steps of one grade open.'],
    ['report-card', 'A report card that was given out', 'Every version stays as the family got it. If the records change later, you see it.', 'Two versions of the first term card of Andoy Bakya. Under version 1 it says that the Filipino grade is different now.'],
    ['awards', 'Awards', 'Who gets the award, who does not, and who cannot be decided on yet.', 'The award list of Grade 7, with one learner still waiting for an answer.'],
    ['vouchers', 'The voucher check', 'Mistakes on a bill, in the order in which to do them.', 'The voucher check of a made-up bill. It found two mistakes, and says how many there are of each kind.'],
    ['set-up', 'School set-up', 'The principal sets the year, terms, sections, classes and fees.', 'The school year and its three terms on the set-up screen.'],
  ];
  const RUN_STEPS = [
    ['Get the project on that computer. Open a terminal in its first folder, and go to the folder to run from.', 'cd solutions/ph-school/run'],
    ['Start it. The first start is the slow one. It took about 5 minutes on our busy test computer, which already had Docker\'s base files. Downloading those comes on top.', 'docker compose up --build --detach --wait'],
    ['See the passwords it made for itself.', 'docker compose run --rm passwords'],
    ['Open this address in a browser on the same computer.', 'http://localhost:8080'],
    ['As the short name of the school, type this.', 'sample-one'],
    ['As your sign-in name, type this, with the "sample staff" password. Instead of cashier you can use registrar, teacher, principal or auditor.', 'cashier@sample-one.example'],
    ['Stop it. Nothing is lost.', 'docker compose stop'],
  ];
  const COPY_STEPS = [
    ['Copy everything into one file. People can go on working. The file goes to the folder run/backups. It is not encrypted and holds every record and the passwords, so lock it away.', 'docker compose run --rm backup'],
    ['Put it back on a new computer, before you start the system there. First put the file in run/backups. Then type this, with the name of your own file.', 'docker compose run --rm restore school-2027-06-14-170000.tar'],
  ];

  const NO_PAYMENT = { amount: '', method: 'Cash', reference: null };

  let rules = null;
  let failed = null;
  let downloads = null;
  // The picked file stays out of the state, so it is never kept with it.
  let picked = null;
  let filled = null;
  let state = null;
  let past = [];
  let errors = {};
  let ui = {
    last: 'This page forgets everything when you close it.',
    learner: 'learner-6', day: null, subject: 'Mathematics', term: 1, through: 1, noRecords: false, draft: { ...BLANK },
    pay: { ...NO_PAYMENT }, voiding: null, reason: '', lrns: {}, planted: '', checked: false, bad: {}, done: {},
  };

  /* Drawing. Text always goes in as text, never as markup. */
  const h = (spec, props, ...kids) => {
    const [tag, ...classes] = spec.split('.');
    const node = document.createElement(tag);
    if (classes.length) node.className = classes.join(' ');
    let value;
    for (const [key, v] of Object.entries(props ?? {})) {
      if (v == null || v === false) continue;
      if (key.startsWith('on')) node.addEventListener(key.slice(2), v);
      else if (key === 'value') value = v;
      else if (key === 'checked') node.checked = v;
      else node.setAttribute(key, v === true ? '' : v);
    }
    node.append(...kids.flat(9).filter(k => k != null && k !== false && k !== ''));
    if (value !== undefined) node.value = value;
    return node;
  };
  const tickMark = () => {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', 'M4 13l6 6L23 1');
    svg.append(path);
    return svg;
  };

  const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
  const WEEKDAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
  const parts = date => date.split('-').map(Number);
  const weekday = date => { const [y, m, d] = parts(date); return WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]; };
  const shortDate = date => { const [y, m, d] = parts(date); return `${d} ${MONTHS[m - 1].slice(0, 3)} ${y}`; };
  const longDate = date => { const [y, m, d] = parts(date); return `${weekday(date)}, ${d} ${MONTHS[m - 1]} ${y}`; };
  const count = (n, one, many = one + 's') => `${n} ${n === 1 ? one : many}`;
  const peso = text => text.startsWith('-') ? '-₱' + text.slice(1) : '₱' + text;

  /* Talking to C#. */
  const ask = (name, ...args) => JSON.parse(rules[name](...args));
  const askState = (name, ...args) => ask(name, JSON.stringify(state), ...args);

  const remember = message => {
    past = [...past.slice(-29), JSON.stringify(state)];
    ui.last = message;
  };

  function apply(change, step) {
    errors = Object.fromEntries(change.errors.map(e => [e.field, e.message]));
    if (!change.state) {
      draw();
      $(Object.keys(errors)[0])?.focus();
      return false;
    }
    remember(change.message);
    state = change.state;
    if (step) ui.done[step] = true;
    return true;
  }

  const go = tab => { errors = {}; if (current() === tab) draw(); else location.hash = tab; };
  const current = () => { const name = location.hash.slice(1); return TABS.some(t => t[0] === name) ? name : 'home'; };
  const pick = id => { ui.learner = id; ui.pay = { ...NO_PAYMENT }; ui.voiding = null; errors = {}; };
  const openFor = (tab, id) => { pick(id); go(tab); };

  /* Small pieces used by more than one page. */
  const field = (id, label, control, hint) => h('div', null,
    h('label', { for: id }, label), control,
    errors[id] ? h('p.error', { id: id + '-error' }, errors[id]) : hint && h('p.hint', null, hint));
  const input = (id, bag, key, more) => h('input', {
    id, value: bag[key] ?? '', autocomplete: 'off', oninput: e => { bag[key] = e.target.value; },
    'aria-invalid': errors[id] ? 'true' : null, 'aria-describedby': errors[id] ? id + '-error' : null, ...more,
  });
  // Not a <form>: a sandboxed frame may refuse to submit one, even to script.
  const entry = (run, ...kids) => h('div.entry', { role: 'group', onkeydown: e => {
    if (e.key === 'Enter' && e.target.matches('input:not([type=checkbox])')) { e.preventDefault(); run(); }
  } }, kids);
  const tick = (id, text, checked, set) => h('label.tick', { for: id }, h('input', { id, type: 'checkbox', checked, onchange: e => set(e.target.checked) }), text);
  const select = (id, options, value, onchange) => h('select', { id, value, onchange: e => onchange(e.target.value) },
    options.map(([v, text]) => h('option', { value: v }, text)));
  const top = (title, text, side) => h('div.top', null, h('div', null, h('h2', null, title), text && h('p', null, text)), side);
  const figure = (label, value, props) => h('div', null, h('dt', null, label), h('dd', props, value));
  const next = (tab, text) => h('div.next', null, h('span', null, 'Next'), h('a.button.main', { href: '#' + tab }, text));
  const learnerPicker = (id, sheet) => h('div', null, h('label', { for: id }, 'Learner'),
    select(id, sheet.rows.map(r => [r.learnerId, r.name]), ui.learner, v => { pick(v); draw(); }));
  const chosen = sheet => sheet.rows.find(r => r.learnerId === ui.learner) ?? sheet.rows[0];

  const views = {
    home() {
      const sheet = askState('ClassSheet');
      const steps = [
        ['learners', 'enrol', 'Enrol a learner', sheet.applicants.length ? `${sheet.applicants[0].name} is waiting.` : 'Nobody is waiting. You can add one.'],
        ['tuition', 'pay', 'Post a payment', `${count(sheet.learnersOverdue, 'learner')} behind on fees.`],
        ['attendance', 'attendance', 'Take today\'s attendance', sheet.todayTaken ? 'Today is complete.' : 'Today is not finished.'],
        ['class-record', 'score', 'Type a score', 'The term grade is worked out as you type.'],
        ['vouchers', 'voucher', 'Run the voucher check', 'Plant a mistake first and see it found.'],
        ['report-card', 'card', 'Look at a report card', 'Drawn from the grades, after any term.'],
      ];
      const first = steps.find(s => !ui.done[s[1]]) ?? steps[0];
      return [
        top('Class sheet', null, h('div.actions', null, h('a.button.main', { href: '#' + first[0] }, 'Next: ' + first[2].toLowerCase()))),
        h('div.two', null,
          h('section', null, classTable(sheet)),
          h('section', null, h('h3', null, 'Try it in this order'),
            h('ul.steps', null, steps.map(([tab, key, title, text]) => h('li', null, h('a', { href: '#' + tab },
              h('span.box', { role: 'img', 'aria-label': ui.done[key] ? 'Done' : 'Not done' }, ui.done[key] && tickMark()),
              h('span', null, h('b', null, title), h('small', null, text)))))),
            h('div.gap', null, field('today', 'Practice date', h('div.actions', null,
              h('input', { id: 'today', type: 'date', value: state.today, style: 'flex:1 1 170px;width:auto', 'aria-invalid': errors.today ? 'true' : null }),
              h('button', { id: 'move-today', type: 'button', onclick: () => { if (apply(askState('MoveToday', $('today').value))) draw(); } }, 'Use this date')),
              'The page pretends it is this day. Move it ahead to see fees fall due.')))),
      ];
    },

    learners() {
      const sheet = askState('ClassSheet');
      const d = ui.draft;
      const fill = id => {
        const l = state.learners.find(x => x.id === id);
        ui.draft = { ...BLANK, lastName: l.lastName, firstName: l.firstName, middleName: l.middleName ?? '', sex: l.sex, birthDate: l.birthDate, lrn: l.lrn ?? '', hasVoucher: true };
        errors = {};
        draw();
        $('enrol').focus();
      };
      const submit = () => {
        const change = askState('Enrol', JSON.stringify(ui.draft));
        if (!apply(change, 'enrol')) return;
        ui.draft = { ...BLANK };
        pick(change.learnerId);
        go('tuition');
      };
      return [
        top('Learners', `${count(sheet.rows.length, 'learner')} enrolled in ${sectionName()}.`),
        h('section', null, h('h3', null, 'Enrol a learner'),
          sheet.applicants.map(a => h('div.note', { style: 'margin-bottom:18px' },
            h('p', null, h('b', null, a.name), ' has applied and is waiting.'),
            h('div.actions', null, h('button', { id: 'fill-' + a.learnerId, type: 'button', onclick: () => fill(a.learnerId) }, 'Copy the application into the form')))),
          entry(submit,
            field('lastName', 'Last name', input('lastName', d, 'lastName')),
            field('firstName', 'First name', input('firstName', d, 'firstName')),
            field('middleName', 'Middle name', input('middleName', d, 'middleName'), 'Leave blank if none.'),
            field('birthDate', 'Birth date', input('birthDate', d, 'birthDate', { type: 'date' })),
            field('sex', 'Sex', select('sex', [['', 'Choose'], ['Male', 'Male'], ['Female', 'Female']], d.sex ?? '', v => { d.sex = v || null; })),
            field('lrn', 'LRN', input('lrn', d, 'lrn', { inputmode: 'numeric' }), '12 digits. Leave blank if there is none yet.'),
            field('plan', 'How they will pay', select('plan', [['Monthly', 'Down payment, then monthly'], ['Full', 'All at once']], d.plan, v => { d.plan = v; })),
            h('div', null, h('span.label', null, 'Papers received'), state.policy.enrolment.documents.map(p => tick('paper-' + p.code, p.name, d.documents.includes(p.code),
              on => { d.documents = on ? [...d.documents, p.code] : d.documents.filter(c => c !== p.code); }))),
            h('div', null, h('span.label', null, 'Discount and voucher'),
              tick('hasSibling', `Sibling here, ${state.policy.siblingDiscountPercent}% off tuition`, d.hasSibling, on => { d.hasSibling = on; }),
              tick('hasVoucher', 'Has a voucher, with its papers', d.hasVoucher, on => { d.hasVoucher = on; })),
            errors.enrol && h('p.error.all', { id: 'enrol-error' }, errors.enrol),
            h('div.all.actions', null, h('button.main', { id: 'enrol', type: 'button', onclick: submit }, 'Enrol and charge the fees'),
              h('span.hint', { style: 'margin:0' }, 'You will go to the statement of account.')))),
        h('section', null, learnerTable(sheet)),
        next('tuition', 'See tuition'),
      ];
    },

    tuition() {
      const sheet = askState('ClassSheet');
      const row = chosen(sheet);
      const s = askState('Account', row.learnerId);
      const owed = s.subsidies.find(p => p.isUnpaid);
      return [
        top('Tuition', s.name, h('div', { style: 'flex:0 1 320px' }, learnerPicker('learner', sheet))),
        h('dl.figures', null,
          figure('Family owes', peso(s.familyOwes), { id: 'family-owes' }),
          figure('Overdue for the family', peso(s.overdue ?? '0.00'), { class: s.overdue ? 'red' : null }),
          s.familyCredit && figure('Kept as credit', peso(s.familyCredit), { id: 'family-credit' }),
          s.subsidies.map(p => figure('Voucher program owes', peso(p.owes), { id: 'voucher-owes' }))),
        owed && h('p.note', { style: 'max-width:none;margin-bottom:24px' }, `The school waits for ${peso(owed.owes)} from the voucher program, not from the family. ${UNPAID_VOUCHER}`),
        h('div.two.even', null,
          h('div', null, payForm(row, s), h('section', null, instalmentTable(s))),
          h('div', null, statementTable(s))),
        next('attendance', 'Take attendance'),
      ];
    },

    attendance() {
      const sheet = askState('ClassSheet');
      const found = state.days.findIndex(d => d.date === ui.day);
      const at = found < 0 ? state.days.length - 1 : found;
      const day = state.days[at];
      const move = n => { ui.day = state.days[at + n].date; draw(); };
      const set = (marks, message) => {
        remember(message);
        day.marks = { ...day.marks, ...marks };
        if (here.every(r => day.marks[r.learnerId])) ui.done.attendance = true;
        draw();
      };
      const here = sheet.rows.filter(r => r.firstDay <= day.date);
      const unmarked = here.filter(r => !day.marks[r.learnerId]);
      const tally = kind => here.filter(r => day.marks[r.learnerId] === kind).length;
      return [
        top('Attendance', longDate(day.date) + (day.date === state.today ? ', today' : ''),
          h('div.actions', null,
            h('button', { id: 'day-before', type: 'button', disabled: at === 0, onclick: () => move(-1) }, 'Day before'),
            h('button', { id: 'day-after', type: 'button', disabled: at === state.days.length - 1, onclick: () => move(1) }, 'Day after'))),
        day.noClassReason ? h('div.note', null, h('p', null, `No classes. ${day.noClassReason}.`)) : h('section', null,
          h('div.actions', { style: 'margin-bottom:12px' },
            unmarked.length > 0 && h('button.main', {
              id: 'rest-present', type: 'button',
              onclick: () => set(Object.fromEntries(unmarked.map(r => [r.learnerId, 'Present'])), `Marked ${count(unmarked.length, 'learner')} present on ${shortDate(day.date)}.`),
            }, unmarked.length === here.length ? 'Mark everyone present' : 'Mark the rest present'),
            h('p', null, unmarked.length ? `${unmarked.length} not marked yet.` : `Complete: ${tally('Present')} present, ${tally('Absent')} absent, ${tally('Late')} late.`)),
          h('ul.roll', null, here.map(r => h('li', null, h('span', null, r.name),
            h('div.mark', { role: 'group', 'aria-label': r.name }, ['Present', 'Absent', 'Late'].map(kind => h('button', {
              id: `${kind}-${r.learnerId}`, type: 'button', class: kind === 'Absent' ? 'a' : null, 'aria-pressed': String(day.marks[r.learnerId] === kind),
              onclick: () => set({ [r.learnerId]: kind }, `${r.name} is marked ${kind.toLowerCase()} on ${shortDate(day.date)}.`),
            }, kind))))))),
        monthSheet(sheet, day),
        next('class-record', 'Open the class record'),
      ];
    },

    'class-record'() {
      const sheet = askState('ClassSheet');
      const record = state.records.find(r => r.subject === ui.subject && r.term === ui.term);
      const answer = askState('ClassRecord', record.id);
      const subjects = [...new Set(state.records.map(r => r.subject))];
      return [
        top('Class record', 'Type raw scores. Leave a box blank if there is no score yet. Zero counts as a score.',
          h('div.actions', null,
            h('div', null, h('label', { for: 'subject' }, 'Subject'), select('subject', subjects.map(s => [s, s]), ui.subject, v => { ui.subject = v; ui.bad = {}; draw(); })),
            h('div', null, h('label', { for: 'term' }, 'Term'), select('term', TERMS, String(ui.term), v => { ui.term = Number(v); ui.bad = {}; draw(); })))),
        answer.partOf && h('p', { id: 'part-of', style: 'margin-bottom:12px' }, `${ui.subject} is a part of ${answer.partOf}. The report card shows both.`),
        h('p.error', { id: 'score-error', role: 'alert' }, Object.values(ui.bad)[0]?.message),
        scoreGrid(sheet, record, answer),
        h('div.actions', { style: 'margin-top:14px' }, fillButton('fill-term', record.id, 'Fill the empty boxes', answer.hasBlanks)),
        workings(answer),
        next('report-card', 'See a report card'),
      ];
    },

    'report-card'() {
      const sheet = askState('ClassSheet');
      const row = chosen(sheet);
      const card = ask('ReportCard', JSON.stringify(state), row.learnerId, ui.through);
      const save = saver(card.fileName, () => rules.ReportCardWorkbook(JSON.stringify(state), row.learnerId, ui.through));
      ui.done.card = true;
      return [
        top('Report card', 'School layout, not the official SF9.', h('div.actions', null,
          learnerPicker('card-learner', sheet),
          h('div', null, h('label', { for: 'through' }, 'Issued after'), select('through', TERMS, String(ui.through), v => { ui.through = Number(v); draw(); })))),
        card.problems.map(p => h('p.error', null, p)),
        h('div.actions', { style: 'margin-bottom:14px' },
          card.sheets.length > 0 && downloads && h('button.main', { id: 'save-card', type: 'button', onclick: save }, 'Save to print'),
          fillButton('fill-year', '', 'Fill the whole year', card.hasBlanks)),
        card.sheets.length > 0 && h('p.hint', { style: 'margin:0 0 10px' }, downloads
          ? `You get an Excel file that is set up for ${card.sheets.length > 1 ? `${card.sheets.length} A4 pages, because this card has long notes` : 'one A4 page'}. Print it from there, because this page cannot print. On a small screen, slide the card sideways.`
          : 'This view cannot print or save files. You can still see the whole card here.'),
        card.sheets.flatMap((s, i) => [i > 0 && h('h4', { style: 'margin-top:14px' }, `Page ${i + 1}`), paper(s, i > 0 ? `card-${i + 1}` : 'card', i > 0 ? `Report card, page ${i + 1}` : 'Report card')]),
        card.sheets[0]?.problems.map(p => h('p.error', null, p)),
        card.results.length > 0 && h('section.gap', { id: 'results' }, h('h3', null, 'At the end of the year'), card.results.map(t => h('p', null, t))),
        card.staffNotes.length > 0 && h('section.gap', { id: 'staff-notes' }, h('h3', null, 'For the school, before it issues this card'),
          h('p.hint', { style: 'margin:0 0 8px' }, 'These notes are never on the card.'), h('ul.plain', null, card.staffNotes.map(t => h('li', null, t)))),
        openRules(card.open),
        ui.through === 3 && awards(),
        h('p.hint', { style: 'margin-top:20px;max-width:none' }, 'Term dates are made up for this page.'),
        h('p.hint', { id: 'never-held', style: 'max-width:none' }, UNPAID_VOUCHER),
        next('forms', 'Open the school forms'),
      ];
    },

    forms() {
      const forms = askState('Forms');
      const months = [...new Set(state.days.map(d => d.date.slice(0, 7)))].reverse();
      const month = months.includes(ui.month) ? ui.month : months[0];
      return [
        top('School forms', 'Four official blanks can be filled in from this class. Five more forms have a school layout.'),
        blankSection(askState('ClassSheet')),
        schoolLayouts(month, months),
        lisCheck(),
        h('table.stack.gap', { id: 'forms-table' }, h('caption', null, 'What each school form still needs'),
          h('thead', null, h('tr', null, ['Form', 'Ready', 'Still missing', 'Layout'].map(t => h('th', { scope: 'col' }, t)))),
          h('tbody', null, forms.map(f => h('tr', null,
            h('th', { scope: 'row' }, h('b', null, f.code), h('small', null, f.name)),
            h('td', { 'data-l': 'Ready' }, h('span', null, f.ready.join('. ') || 'Nothing yet')),
            h('td', { 'data-l': 'Missing' }, h('span', null, f.missing.join('. ') || 'Nothing')),
            h('td', { 'data-l': 'Layout' }, h('span', null, f.layout)))))),
        next('vouchers', 'Run the voucher check'),
      ];
    },

    vouchers() {
      const report = askState('CheckVouchers', ui.planted);
      const plant = code => {
        const isFromMore = ui.moreMistakes && of('').every(c => c.code !== code) && code !== '';
        ui.planted = code;
        ui.checked = false;
        // The long list closes, so that what was planted and the button to run are next to each other.
        if (isFromMore) ui.moreMistakes = false;
        draw();
        if (isFromMore) $('run-check').focus();
      };
      const choices = (label, list) => h('div.choices', { role: 'group', 'aria-label': label }, list.map(c => h('button', {
        id: 'plant-' + (c.code || 'none'), type: 'button', 'aria-pressed': String(ui.planted === c.code), onclick: () => plant(c.code),
      }, c.label)));
      const of = group => report.choices.filter(c => c.group === group);
      const run = () => { ui.checked = true; ui.done.voucher = true; draw(); $('findings').focus(); };
      return [
        top('Voucher check', `${report.bill} to the government has ${count(report.rows.length, 'line')}, ${peso(report.total)} in all.`),
        h('section', null, h('h3', null, 'Plant a mistake'),
          choices('Plant a mistake', [{ code: '', label: 'No mistake' }, ...of('')]),
          h('details.more-choices', { open: ui.moreMistakes, ontoggle: e => { if (e.target.isConnected) ui.moreMistakes = e.target.open; } }, h('summary', { id: 'more-mistakes' }, 'More to try'),
            [...new Set(report.choices.map(c => c.group).filter(Boolean))].map(g => [h('h4', null, h('b', null, g)), choices(g, of(g))])),
          h('p', { id: 'planted', style: 'margin:12px 0' }, report.planted ?? 'These are the school\'s own records.'),
          h('div.actions', null, h('button.main', { id: 'run-check', type: 'button', onclick: run }, 'Run the check'),
            h('span.hint', { style: 'margin:0' }, 'What you plant goes into a copy. Nothing else on this page changes.'))),
        ui.checked && voucherFindings(report),
        h('section', null, voucherTable(report)),
        next('needs', 'See what I need from you'),
      ];
    },

    real() {
      return [
        top('The real system', 'These are pictures of the screens the staff of a school use. Unlike this page, it keeps everything, and each person signs in. No real school has used it yet.'),
        h('ol.pictures', null, PICTURES.map(picture)),
        h('section.gap', { id: 'run' }, h('h3', null, 'Run it on your own computer'),
          h('p', null, 'It starts with two made-up schools in it. Please do not type in a real child\'s details.'),
          h('p.needs', null, h('b', null, 'What it needs: '), 'Docker Desktop on Windows or Mac, or Docker with the compose plugin on Linux. About 5 GB of free disk space, and the internet for the first start.'),
          h('ol.run', null, RUN_STEPS.map(([text, code], i) => command(text, code, i))),
          h('h4', { id: 'copies' }, h('b', null, 'Make a copy, and put it back')),
          h('ol.run', null, COPY_STEPS.map(([text, code], i) => command(text, code, RUN_STEPS.length + i))),
          h('h4', { id: 'office' }, h('b', null, 'More computers in one office')),
          h('p', null, 'As it comes, only this computer can open it. You can turn on a secure connection for the other computers of the office. The steps are in ', h('code', null, 'solutions/ph-school/README.md'), ', under "More than one computer". Never open it to the internet.'),
          h('p.gap', null, 'To try it with one class for one term, follow the guide in the project: ', h('code', { id: 'guide' }, 'solutions/ph-school/docs/first-term.md'), '. It begins with what a school settles before a real learner goes in.')),
        next('needs', 'What it does, and what is open'),
      ];
    },

    needs() {
      return [
        top('What I need from you', `None of these is urgent. The work goes on without them. The first one helps most. Updated ${shortDate(status.updated)}.`),
        h('ul.list', null, status.needs.map(n => h('li', null, h('h3', null, n.title), h('p', null, n.why), h('p', null, h('b', null, 'What to send: '), n.send)))),
        h('section.gap', { id: 'open' }, h('h3', null, 'What is not done'), h('ul.plain', null, status.open.map(t => h('li', null, t)))),
        h('div.two.even.gap', null,
          h('section', { id: 'real-works' }, h('h3', null, 'What the real system does'), h('ul.plain', null, status.real.map(t => h('li', null, t)))),
          h('section', { id: 'page-works' }, h('h3', null, 'What this page does'), h('ul.plain', null, status.works.map(t => h('li', null, t))))),
        next('home', 'Back to the class sheet'),
      ];
    },
  };

  const command = (text, code, i) => h('li', null, h('p', null, text), h('div.actions.address', null,
    h('code', { id: 'run-' + i }, code), h('button', { id: 'copy-run-' + i, type: 'button', 'aria-label': 'Copy ' + code, onclick: copier(() => code) }, 'Copy')));

  function picture([name, title, text, alt]) {
    const src = size => `pictures/${name}-${size}.webp`;
    return h('li', { id: 'picture-' + name }, h('div', null, h('h3', null, title), h('p', null, text)),
      h('picture', null, h('source', { media: '(min-width:900px)', srcset: src('wide'), width: 2200, height: 1576 }),
        h('img', { src: src('phone'), width: 780, height: 1576, loading: 'lazy', decoding: 'async', alt: alt + ' Made-up learners.' })));
  }

  /* Nobody is left out of the list without a reason. */
  function awards() {
    const list = ask('Awards', JSON.stringify(state), ui.noRecords);
    const reasons = [...new Set(list.notDecided.map(n => n.reason))];
    return h('section.gap', { id: 'awards' }, h('h3', null, 'Academic Excellence Award, whole class'),
      tick('no-records', 'The school says that nobody in this class has a derogatory record this year', ui.noRecords, v => { ui.noRecords = v; draw(); }),
      h('p', { id: 'awardees' }, list.awardees.length ? `Qualified, in alphabetical order: ${list.awardees.join('; ')}` : list.notDecided.length ? 'Nobody can be named yet.' : 'Nobody qualifies.'),
      reasons.map(reason => h('p.not-decided', null, h('b', null, 'Not decided yet. '), reason, h('br'), list.notDecided.filter(n => n.reason === reason).map(n => n.name).join('; '))),
      list.couldDiffer.length > 0 && h('p', { id: 'could-differ' }, `Another answer to an open rule would change this for: ${list.couldDiffer.join('; ')}.`),
      list.openQuestion && h('p.hint', { style: 'max-width:none' }, 'This rule is not confirmed yet. ' + list.openQuestion));
  }

  const TERMS = [['1', 'Term 1'], ['2', 'Term 2'], ['3', 'Term 3']];

  const fillButton = (id, recordId, text, hasBlanks) => hasBlanks && [
    h('button', { id, type: 'button', onclick: () => { ui.bad = {}; if (apply(askState('FillScores', recordId), 'score')) draw(); } }, text),
    h('span.hint', { style: 'margin:0' }, 'With made-up scores, so you can see finished grades.'),
  ];

  /* Rules nobody has confirmed. Another grade is named only when the open question would change it. */
  function openRules(open) {
    if (!open.length) return null;
    const changes = open.filter(r => r.others.length);
    const line = r => h('li', null, h('b', null, 'This rule is not confirmed yet. '), r.question, r.others.map(o => h('span.other', null, o)));
    const rest = open.filter(r => !r.others.length);
    return h('section.quiet', { id: 'open-rules' },
      changes.length > 0 && [h('p', null, 'Another answer would change a grade here:'), h('ul.plain', null, changes.map(line))],
      rest.length > 0 && h('details', null, h('summary', null, `${count(rest.length, 'rule')} used here ${rest.length === 1 ? 'is' : 'are'} not confirmed yet`), h('ul.plain', null, rest.map(line))));
  }

  const gradeCell = g => h('button.grade.' + g.state, {
    id: 'grade-' + g.learnerId, type: 'button', 'aria-pressed': String(g.learnerId === ui.learner),
    'aria-label': `${g.name}, term grade ${g.grade ?? 'not given yet'}. Show how`,
    onclick: () => { ui.learner = g.learnerId; draw(); $('workings-title').focus(); },
  }, g.grade ?? (g.state === 'Held' ? 'Held' : 'None'), g.or.length > 0 && h('small', null, 'or ' + g.or.join(', ')));

  function workings(answer) {
    const g = answer.learners.find(l => l.learnerId === ui.learner) ?? answer.learners[0];
    return h('section.gap', { id: 'workings' },
      h('h3', { id: 'workings-title', tabindex: -1 }, g.name + ', ', h('span.whole', null, g.state === 'Given' ? `term grade ${g.grade}` : 'no term grade yet')),
      g.descriptor && h('p', null, `Descriptor: ${g.descriptor}.`),
      g.reasons.length > 0 && h('div.note', { id: 'held' }, h('p', null, h('b', null, g.state === 'Held' ? 'The grade waits, because:' : 'No grade can be given, because:')), h('ul.plain', null, g.reasons.map(t => h('li', null, t)))),
      g.warnings.map(t => h('p.hint', null, t)),
      g.steps.length > 0 && h('table.fit.steps-table', { id: 'steps' },
        h('thead', null, h('tr', null, h('th', { scope: 'col' }, 'Part'), ['Score', 'Percent', 'Counts for'].map(t => h('th.num', { scope: 'col' }, t)))),
        h('tbody', null, g.steps.map(s => h('tr', { class: s.isPart ? 'part' : null }, h('th', { scope: 'row' }, s.name, h('small', null, s.share)), h('td.num', null, s.raw), h('td.num', null, s.percentage), h('td.num', null, s.weighted)))),
        g.initial && h('tfoot', null,
          h('tr', null, h('th', { scope: 'row', colspan: 3 }, 'Added up'), h('td.num', null, g.initial)),
          h('tr', null, h('th', { scope: 'row', colspan: 3 }, 'Term grade'), h('td.num', { id: 'term-grade' }, g.grade)))),
      g.floor && h('p', { id: 'floor', style: 'margin-top:10px' }, g.floor),
      g.steps.length > 0 && h('p.hint', null, 'Shown with two decimals. ', answer.weightSource && `Shares: ${answer.weightSource}`),
      openRules(g.open));
  }

  const sectionName = () => `Grade ${state.section.gradeLevel} ${state.section.name}`;

  const bySex = (sheet, columns, row) => ['Male', 'Female'].flatMap(sex => {
    const rows = sheet.rows.filter(r => r.sex === sex);
    return rows.length ? [h('tr.group', null, h('th', { colspan: columns, scope: 'colgroup' }, `${sex}, ${rows.length}`)), ...rows.map(row)] : [];
  });

  function classTable(sheet) {
    const heads = [['Family owes'], ['Voucher owes'], ['Absent'], ['No score', 'wide-only']];
    return [h('table.pad.fit', null,
      h('thead', null, h('tr', null, h('th', { scope: 'col' }, 'Name'), heads.map(([t, c]) => h('th', { scope: 'col', class: 'num ' + (c ?? '') }, t)))),
      h('tbody', null, bySex(sheet, 5, r => h('tr', null,
        h('th', { scope: 'row' }, r.name, h('small', null, r.lrn ? 'LRN ' + r.lrn : h('span.red', null, 'No LRN yet'))),
        h('td.num', null, h('a', { href: '#tuition', onclick: () => pick(r.learnerId), 'aria-label': `Family of ${r.name} owes ${r.familyOwes}` }, r.familyOwes), r.overdue && h('small.red', null, r.overdue + ' overdue')),
        h('td.num', null, r.subsidyOwes),
        h('td.num', null, String(r.absent)),
        h('td.num.wide-only', null, String(r.scoresMissing))))),
      h('tfoot', null, h('tr', null, h('th', { scope: 'row' }, count(sheet.rows.length, 'learner')), h('td.num', null, sheet.familiesOwe), h('td.num', null, sheet.subsidiesOwe), h('td'), h('td.wide-only')))),
      h('p.hint', null, 'Families and the voucher program are counted apart. A late voucher is never the learner\'s debt.')];
  }

  function learnerTable(sheet) {
    const save = id => {
      const change = askState('SetLrn', id, ui.lrns[id] ?? '');
      if (change.errors.length) { errors = { ['lrn-' + id]: change.errors[0].message }; draw(); $('lrn-' + id).focus(); return; }
      apply(change);
      delete ui.lrns[id];
      draw();
    };
    return h('table.stack.pad.mid', null, h('caption', null, 'Class list'),
      h('thead', null, h('tr', null, ['Name', 'LRN', 'Papers to follow', 'Open'].map(t => h('th', { scope: 'col' }, t)))),
      h('tbody', null, sheet.rows.map(r => {
        const id = 'lrn-' + r.learnerId;
        return h('tr', null,
          h('th', { scope: 'row' }, r.name),
          h('td', { 'data-l': 'LRN' }, r.lrn ?? h('div', null, h('div.actions', null,
            input(id, ui.lrns, r.learnerId, { 'aria-label': 'LRN of ' + r.name, inputmode: 'numeric', placeholder: '12 digits', style: 'flex:1 1 140px;width:auto' }),
            h('button', { id: 'save-' + id, type: 'button', onclick: () => save(r.learnerId) }, 'Save')),
            errors[id] && h('p.error', { id: id + '-error' }, errors[id]))),
          h('td', { 'data-l': 'To follow' }, r.toFollow.join(', ')),
          h('td', { 'data-l': 'Open' }, h('button.link', { type: 'button', 'aria-label': 'Statement of ' + r.name, onclick: () => openFor('tuition', r.learnerId) }, 'Statement of account')));
      })));
  }

  function payForm(row, s) {
    ui.pay.reference ??= s.nextReference;
    const post = acceptedReference => {
      if (!apply(askState('Pay', JSON.stringify({ learnerId: row.learnerId, ...ui.pay, acceptedReference })), 'pay')) return;
      ui.pay = { ...NO_PAYMENT, method: ui.pay.method };
      draw();
    };
    const submit = () => post(null);
    const asked = ui.pay.reference;
    return h('section', null, h('h3', null, 'Post a payment from the family'), entry(submit,
      field('amount', 'Amount in pesos', input('amount', ui.pay, 'amount', { inputmode: 'decimal', placeholder: s.suggestedPayment })),
      field('reference', 'Reference number', input('reference', ui.pay, 'reference')),
      field('method', 'Paid by', select('method', ['Cash', 'Bank transfer', 'E-wallet', 'Check'].map(m => [m, m]), ui.pay.method, v => { ui.pay.method = v; })),
      errors.reused && h('div.note.bad.all', { id: 'reused', tabindex: -1, role: 'alert' },
        h('p', null, h('b', null, 'This reference number was used before. '), errors.reused),
        h('div.actions', null, h('button', { id: 'reuse', type: 'button', onclick: () => post(asked) }, 'Post it anyway'),
          h('button', { id: 'change-reference', type: 'button', onclick: () => { errors = {}; draw(); $('reference').select(); } }, 'Change the number'))),
      h('div.all.actions', null, h('button.main', { id: 'post', type: 'button', onclick: submit }, 'Post payment'),
        s.suggestedPayment && h('button', { id: 'suggest', type: 'button', onclick: () => { ui.pay.amount = s.suggestedPayment; errors = {}; draw(); $('post').focus(); } },
          `Use ${s.suggestedPayment}, ${s.overdue ? 'the overdue amount' : 'the next instalment'}`)),
      h('p.hint.all', { style: 'margin:0' }, 'This is a record of a payment. It is not an official receipt.')));
  }

  const INSTALMENT = { Paid: 'Paid', PartlyPaid: 'Partly paid', Overdue: 'Overdue', NotYetDue: 'Not yet due' };
  function instalmentTable(s) {
    return h('table.fit', { id: 'instalments' }, h('caption', null, s.plan === 'Full' ? 'One payment' : 'Down payment, then monthly'),
      h('thead', null, h('tr', null, h('th', { scope: 'col' }, 'Due'), h('th.num', { scope: 'col' }, 'Amount'), h('th.num', { scope: 'col' }, 'Left to pay'), h('th', { scope: 'col' }, 'Status'))),
      h('tbody', null, s.instalments.map(i => h('tr', null, h('td', null, shortDate(i.due)), h('td.num', null, i.amount), h('td.num', null, i.left),
        h('td', { class: i.status === 'Overdue' ? 'red' : null }, INSTALMENT[i.status]))),
        s.dueDateNotDecided && h('tr', { id: 'undecided' }, h('td', null, 'No date yet', h('small', null, 'The voucher was taken back')), h('td'), h('td.num', null, s.dueDateNotDecided), h('td', null, 'Due date not decided'))),
      h('tfoot', null, h('tr', null, h('th', { scope: 'row', colspan: 2 }, 'All that is left to pay'), h('td.num', { id: 'left-in-all' }, s.leftOnInstalments), h('td'))));
  }

  function statementTable(s) {
    const text = () => {
      const line = l => [shortDate(l.date), l.detail + (l.voidReason ? ` (${l.voidReason})` : ''), l.fromSubsidy ? `${l.fromSubsidy} from the voucher program` : l.amount, l.familyBalance].join('\t');
      return [`Statement of account, ${s.name}`, shortDate(state.today), ...s.lines.map(line), `Family owes\t${s.familyOwes}`, ...s.subsidies.map(p => `${p.name} program owes\t${p.owes}`)].join('\n');
    };
    const confirmVoid = line => { if (apply(askState('VoidPayment', line.id, ui.reason))) { ui.voiding = null; ui.reason = ''; draw(); } };
    const voidForm = l => h('tr', null, h('td', { colspan: 3 }, h('div.note.bad', null,
      field('reason', `Why ${l.isVoucher ? 'take back the voucher of' : 'void'} ${l.amount.replace('-', '')}?`, input('reason', ui, 'reason'), 'The line stays on the statement, crossed out.'),
      h('div.actions', { style: 'margin-top:12px' }, h('button.main', { id: 'void-now', type: 'button', onclick: () => confirmVoid(l) }, l.isVoucher ? 'Take it back' : 'Void it'),
        h('button', { id: 'void-no', type: 'button', onclick: () => { ui.voiding = null; errors = {}; draw(); } }, 'Keep it')))));
    const row = l => h(l.isVoided ? 'tr.off' : 'tr', null,
      h('td', null, h('span.cross', null, l.detail), h('small', null, shortDate(l.date)), l.voidReason && h('small.red', null, 'Reason: ' + l.voidReason),
        l.fromSubsidy && h('small', null, 'From the program. The family\'s balance stays the same.'),
        l.canVoid && ui.voiding !== l.id && h('button.link', { id: 'void-' + l.id, type: 'button', onclick: () => { ui.voiding = l.id; ui.reason = ''; errors = {}; draw(); $('reason').focus(); } }, l.isVoucher ? 'Take the voucher back' : 'Void this payment')),
      h('td.num', null, l.fromSubsidy ? h('small', { style: 'margin:0' }, `(${l.fromSubsidy})`) : h('span.cross', null, l.amount)), h('td.num', null, l.familyBalance));
    return h('section', null, h('table.fit', { id: 'statement' }, h('caption', null, 'Statement of account'),
      h('thead', null, h('tr', null, h('th', { scope: 'col' }, 'Date and detail'), h('th.num', { scope: 'col' }, 'Amount'), h('th.num', { scope: 'col' }, 'Family balance'))),
      h('tbody', null, s.lines.flatMap(l => ui.voiding === l.id ? [row(l), voidForm(l)] : [row(l)])),
      h('tfoot', null, h('tr', null, h('th', { scope: 'row', colspan: 2 }, 'Family owes'), h('td.num', null, s.familyOwes)),
        s.subsidies.map(p => h('tr', null, h('th', { scope: 'row', colspan: 2 }, 'Voucher program owes'), h('td.num', null, p.owes))))),
      h('div.actions', { style: 'margin-top:12px' }, h('button', { id: 'copy', type: 'button', onclick: copier(text) }, 'Copy statement')),
      h('p.hint', null, s.feeSource, s.voucherSource && ' ' + s.voucherSource));
  }

  /* The sheet is paper, so it stays black on white in both themes. */
  function paper(sheet, id, label, kind) {
    const px = n => n ? Math.round(n * 7 + 5) : 0;
    const cell = c => h('td', {
      colspan: c.colSpan > 1 ? c.colSpan : null, rowspan: c.rowSpan > 1 ? c.rowSpan : null, class: [c.border && (c.onlyUnderline ? 'under' : 'line'), c.top && 'at-top'].filter(Boolean).join(' ') || null,
      style: `text-align:${{ Left: 'left', Centre: 'center', Right: 'right' }[c.align]};font-weight:${c.bold ? 700 : 400};font-size:${Math.round((c.fontSize ?? 11) * 1.25)}px${/^#[0-9a-f]{6}$/i.test(c.fill ?? '') ? ';background:' + c.fill : ''}`,
    }, c.text);
    return h('div.scroll.paper' + (kind ?? ''), { id, tabindex: 0, role: 'region', 'aria-label': label }, h('table', { style: `width:${sheet.widths.reduce((sum, w) => sum + px(w), 0)}px` },
      h('colgroup', null, sheet.widths.map(w => h('col', { style: `width:${px(w)}px` }))),
      h('tbody', null, sheet.rows.map(r => h('tr', { style: r.height ? `height:${Math.round(r.height * 4 / 3)}px` : null }, r.cells.map(cell))))));
  }

  const saver = (filename, base64) => async e => {
    const button = e.currentTarget;
    try {
      await downloads.save({ filename, data: Uint8Array.from(atob(base64()), c => c.charCodeAt(0)) });
      button.textContent = 'Saved';
    } catch (error) {
      button.textContent = error?.code === 'declined' ? 'Not saved. Press to try again' : 'Saving does not work here';
    }
  };

  // The older way comes first, because a page inside another page may not use the clipboard itself.
  const copyOldWay = text => {
    const box = h('textarea', { value: text, readonly: true, 'aria-hidden': 'true', style: 'position:fixed;top:0;left:0;opacity:0' });
    document.body.append(box);
    box.select();
    const copied = document.execCommand('copy');
    box.remove();
    return copied;
  };
  const copier = text => async e => {
    const button = e.currentTarget;
    let copied = copyOldWay(text());
    button.focus({ preventScroll: true });
    if (!copied) try { await navigator.clipboard.writeText(text()); copied = true; } catch { /* said on the button */ }
    button.textContent = copied ? 'Copied' : 'Copying is blocked here';
  };

  /* An official blank, picked from the visitor's own computer and filled here. */
  function pickBlank(blanks) {
    const refuse = problem => { filled = { problem, copies: [], notes: [], changed: [] }; draw(); $('blank-problem').focus(); };
    return async e => {
      const file = e.target.files[0];
      if (!file) return;
      picked = null;
      if (file.size > blanks.maxBytes) { refuse(blanks.tooBig); return; }
      filled = null;
      $('blank-status').textContent = 'Filling in the form. This takes a few seconds.';
      try {
        const [bytes] = await Promise.all([new Uint8Array(await file.arrayBuffer()), new Promise(done => setTimeout(done, 60))]);
        let text = '';
        for (let i = 0; i < bytes.length; i += 32768) text += String.fromCharCode(...bytes.subarray(i, i + 32768));
        const answer = askState('FillBlank', ui.learner, btoa(text));
        if (answer.problem) { refuse(answer.problem); return; }
        picked = { name: file.name, data: btoa(text) };
        filled = { ...answer, from: state, asked: ui.learner };
      } catch (error) {
        console.error(error);
        refuse(blanks.unreadable);
        return;
      }
      if (current() !== 'forms') return;
      draw();
      $('filled').focus();
    };
  }

  function filledForm(blanks, sheet) {
    if (filled.from !== state || (filled.learnerId && filled.asked !== ui.learner)) filled = { ...askState('FillBlank', ui.learner, picked.data), from: state, asked: ui.learner };
    const form = blanks.forms.find(f => f.code === filled.code);
    return h('div.gap', null,
      h('h3', { id: 'filled', tabindex: -1 }, `${filled.code} is filled in`),
      h('p.hint', null, `From your file ${picked.name}.`),
      form.needsLearner && h('div', { style: 'max-width:320px;margin:10px 0' }, learnerPicker('blank-learner', sheet)),
      filled.copies.map((copy, i) => [
        h('p', { class: 'filled-count' }, filled.copies.length > 1 && `Copy ${i + 1} of ${filled.copies.length}. `, `${count(copy.boxes, 'box', 'boxes')} filled in. They are yellow below, but not in the file. Names that earlier editors left in the blank are taken out.${filled.hadLeftovers ? ' Things left over in DepEd\'s file are cleared.' : ''}${filled.changed.length > 0 ? '' : ' Nothing else was changed.'}`),
        h('div.actions', { style: 'margin:12px 0' }, downloads
          ? h('button.main', { id: 'save-form-' + i, type: 'button', onclick: saver(copy.fileName, () => copy.data) }, 'Save the filled form')
          : h('p.hint', { style: 'margin:0' }, 'This view cannot save files. You can still see here what goes into the form.')),
        filled.changed.length > 0 && h('div', { class: 'filled-changed' }, h('p', null, 'Changed, so that everything has room. Nothing else was changed.'), h('ul.plain', null, filled.changed.map(c => h('li', null, c)))),
        copy.sheets.map((s, n) => paper(s, `filled-${i}-${n}`, `${filled.code}, what was filled in`, '.tall')),
      ]),
      h('p.hint', null, 'This drawing leaves out the lines and logos of the form. Slide it up or sideways to see the rest.'),
      filled.notes.length > 0 && h('ul.plain', { id: 'filled-notes' }, filled.notes.map(n => h('li', null, n))));
  }

  function blankSection(sheet) {
    const blanks = ask('OfficialBlanks');
    const shown = filled?.code ? blanks.forms.filter(f => f.code === filled.code) : blanks.forms;
    return h('section', { id: 'official' }, h('h3', null, 'Fill in an official blank'),
      h('p', null, 'Pick a blank SF5, SF6, SF8, or SF10 for junior high school from your computer. You get the same file back with this made-up class in it.'),
      h('p.hint', { id: 'other-maps' }, 'The system can also fill SF1 to SF7 and SF10 for senior high, without the parts about a semester, SF5 for kindergarten, and SF10 for elementary. They do not fit a Grade 7 class, so this page does not offer them.'),
      h('div.address', null, h('span.label', null, 'Where DepEd keeps the blanks'),
        h('div.actions', null, h('code', { id: 'address' }, blanks.address), h('button', { id: 'copy-address', type: 'button', onclick: copier(() => blanks.address) }, 'Copy the address')),
        h('p.hint', null, 'Look there for ', blanks.forms.map((f, i) => [i > 0 && (i === blanks.forms.length - 1 ? ' or ' : ', '), `"${f.nameOnTheSite}"`]), '.')),
      h('div.pick', null, h('label', { for: 'blank' }, 'Your blank form'),
        h('input', { id: 'blank', type: 'file', accept: '.xlsx', 'aria-describedby': 'stays', onchange: pickBlank(blanks) }),
        h('p.hint', { id: 'stays' }, 'The file stays in your browser. It is not sent anywhere.')),
      h('p', { id: 'blank-status', role: 'status' }),
      filled?.problem && h('div.note.bad', { id: 'blank-problem', tabindex: -1, role: 'alert' }, h('p', null, h('b', null, filled.problem.what)), h('p', null, filled.problem.toDo), h('p', null, 'DepEd\'s page: ', h('code', null, blanks.address))),
      filled?.code && filledForm(blanks, sheet),
      h('div.gap.two.even', { id: 'stays-empty' }, shown.map(f => h('section', null, h('h4', null, h('b', null, `What stays empty in ${f.code}, and why`)),
        h('ul.plain', null, f.staysEmpty.map(p => h('li', null, h('b', null, p.what + '. '), p.why)))))));
  }

  /* The forms nobody here has an official blank for, in the school's own layout. */
  function schoolLayouts(month, months) {
    const forms = ask('SchoolForms');
    const chosen = forms.find(f => f.code === ui.schoolForm) ?? forms[0];
    const view = askState('SchoolForm', chosen.code, month);
    const source = view.sheets[0].source;
    return h('section.gap', { id: 'school-layouts' }, h('h3', null, 'Forms in a school layout'),
      h('p', { id: 'own-layout' }, 'This is the school\'s own layout. It is not the official form, and DepEd has not checked it.'),
      h('p', { style: 'margin-top:6px' }, 'Nobody here has found the official blank of these forms for Grade 7.'),
      h('div.pickers', null,
        h('div', null, h('label', { for: 'school-form' }, 'Form'), select('school-form', forms.map(f => [f.code, `${f.code}, ${f.name}`]), chosen.code, v => { ui.schoolForm = v; draw(); })),
        chosen.isMonthly && h('div', null, h('label', { for: 'sheet-month' }, 'Month'),
          select('sheet-month', months.map(m => [m, `${MONTHS[Number(m.slice(5)) - 1]} ${m.slice(0, 4)}`]), month, v => { ui.month = v; draw(); }))),
      h('p.hint', { style: 'margin:0 0 10px' }, 'Slide the sheet sideways to see all of it.'),
      view.sheets.flatMap((s, i) => [i > 0 && h('h4', { style: 'margin-top:14px' }, `Sheet ${i + 1}`), paper(s, i > 0 ? `paper-${i + 1}` : 'paper', i > 0 ? `${chosen.name}, sheet ${i + 1}` : chosen.name, '.tall')]),
      view.sheets[0].problems.map(p => h('p.error', null, p)),
      h('div.actions', { style: 'margin-top:12px' }, downloads
        ? h('button.main', { id: 'save-xlsx', type: 'button', onclick: saver(view.fileName, () => rules.SchoolFormWorkbook(JSON.stringify(state), chosen.code, month)) }, 'Save as an Excel file')
        : h('p.hint', { style: 'margin:0' }, 'This view cannot save files. You can still see the sheet here.')),
      h('div.gap.two.even', { id: 'layout-notes' },
        h('section', null, h('h4', null, h('b', null, `What stays empty in ${chosen.code}, and why`)),
          h('ul.plain', null, view.staysEmpty.map(p => h('li', null, h('b', null, p.what + '. '), p.why)))),
        view.notes.length > 0 && h('section', null, h('h4', null, h('b', null, 'Good to know')), h('ul.plain', null, view.notes.map(n => h('li', null, n))))),
      h('details', null, h('summary', null, 'Where this layout comes from'), h('p.hint', null, source), h('ul.plain', null, view.open.map(o => h('li', null, o)))));
  }

  const LIS_TAGS = { Error: 'A DepEd guide asks for this', Warning: 'Look at it. LIS may take it' };
  function lisCheck() {
    const report = askState('CheckLis');
    return h('section.gap', { id: 'lis' }, h('h3', null, 'Is the class ready for LIS?'),
      h('p', null, 'LIS is DepEd\'s list of learners. This check says what to put right before you type the class there.'),
      h('ul.plain', { id: 'lis-upload' }, ['For school year 2015-2016, DepEd let private schools upload this list.', 'The newer guides show typing on screen.',
        'Nobody has confirmed if upload still works.', 'Ask your division office.'].map(t => h('li', null, t))),
      h('p.hint', null, 'This page never signs in to LIS and sends nothing.'),
      h('p.hint', null, 'It does not ask for a mother or a guardian when a learner enrols, so the check finds them missing.'),
      h('p', { id: 'lis-count', style: 'margin:12px 0' }, h('b', null, report.groups.length === 0
        ? `Nothing found for ${count(report.learners, 'learner')}. LIS can still refuse a learner.`
        : `${count(report.learners, 'learner')}: ${count(report.errors, 'error')} and ${count(report.warnings, 'warning')}, in ${count(report.groups.length, 'group')}.`)),
      report.groups.map(g => h('article.finding.' + g.severity, { 'data-code': g.code },
        h('p', null, h('span.tag.' + g.severity, null, g.severity), ' ', h('b', null, g.heading)),
        h('dl', null,
          h('dt', null, 'Who'), h('dd', null, g.everyone ? `All ${report.learners} learners.` : g.people.map(p => h('div', null, p))),
          h('dt', null, 'What to do'), h('dd', null, g.action),
          h('dt', null, 'Rests on'), h('dd', null, g.restsOn)))),
      report.groups.length > 0 && h('ul.plain', null, Object.entries(LIS_TAGS).map(([tag, meaning]) => h('li', null, h('b', null, tag + '. '), meaning + '.'))));
  }

  const MARKS = { Present: ['', 'present'], Absent: ['x', 'absent'], Late: ['L', 'late'] };
  function monthSheet(sheet, day) {
    const month = day.date.slice(0, 7);
    const days = state.days.filter(d => d.date.startsWith(month));
    const counted = askState('Month', month);
    const of = id => counted.rows.find(r => r.learnerId === id);
    const some = n => n === undefined ? '' : String(n);
    const shade = d => d.date === day.date ? 'now' : d.noClassReason ? 'off' : null;
    return h('section', null, h('h3', null, counted.title),
      h('dl.figures', { id: 'month-counts' },
        figure('School days counted', String(counted.schoolDays)),
        figure('Average present a day', counted.averageAttendance ?? 'None yet'),
        counted.daysNotFinished > 0 && figure('Days not finished', String(counted.daysNotFinished), { class: 'red' })),
      counted.problems.map(p => h('p.error', null, p)),
      h('p.hint', { style: 'margin:-6px 0 10px' }, 'x is absent, L is late, a dot is present. Shaded days had no classes. A day counts only when everyone is marked.'),
      h('div.scroll', { id: 'month', tabindex: 0, role: 'region', 'aria-label': 'Month sheet' }, h('table.sheet', null,
        h('thead', null, h('tr', null, h('th.name', { scope: 'col' }, 'Name'),
          days.map(d => h('th', { scope: 'col', class: shade(d) }, h('span', { 'aria-hidden': 'true' }, weekday(d.date).slice(0, weekday(d.date) === 'Thursday' ? 2 : 1)), h('br'), String(parts(d.date)[2]))),
          h('th', { scope: 'col' }, 'Absent'), h('th', { scope: 'col' }, 'Late'), h('th', { scope: 'col' }, 'Present'))),
        h('tbody', null, sheet.rows.map(r => h('tr', null, h('th.name', { scope: 'row' }, r.name),
          days.map(d => { const kind = d.marks[r.learnerId]; return h('td', { class: shade(d), 'aria-label': kind ? MARKS[kind][1] : 'not marked' }, kind === 'Absent' ? h('b.red', null, 'x') : kind === 'Late' ? h('b', null, 'L') : kind ? '·' : ''); }),
          h('td', null, some(of(r.learnerId)?.absent)), h('td', null, some(of(r.learnerId)?.late)), h('td', null, some(of(r.learnerId)?.present))))))));
  }

  /* Only the grades are drawn again, so the box being typed in keeps its place. */
  function showGrades(record) {
    const answer = askState('ClassRecord', record.id);
    for (const g of answer.learners) $('grade-' + g.learnerId).replaceWith(gradeCell(g));
    $('workings').replaceWith(workings(answer));
  }

  function scoreGrid(sheet, record, answer) {
    const change = (row, i, e) => {
      const key = `${record.id}-${row.learnerId}-${i}`;
      const box = e.target;
      const item = record.items[i];
      const check = ask('CheckScore', box.value, String(item.highest));
      const before = record.scores[row.learnerId]?.[i] ?? null;
      box.setAttribute('aria-invalid', String(!check.ok));
      if (check.ok) delete ui.bad[key]; else ui.bad[key] = { text: box.value, message: `${row.name}, ${item.name}: ${check.message} The old score is kept.` };
      $('score-error').textContent = Object.values(ui.bad)[0]?.message ?? '';
      if (!check.ok || check.value === before) return;
      remember(check.value === null ? `${row.name}: ${item.name} cleared.` : `${row.name}: ${item.name} saved, ${check.value} of ${item.highest}.`);
      record.scores[row.learnerId] ??= record.items.map(() => null);
      record.scores[row.learnerId][i] = check.value;
      ui.done.score = true;
      showGrades(record);
      drawBar();
    };
    const keys = (n, i) => e => {
      const down = { Enter: 1, ArrowDown: 1, ArrowUp: -1 }[e.key];
      if (!down) return;
      e.preventDefault();
      $(`score-${n + down}-${i}`)?.focus();
    };
    return h('div.scroll', { id: 'grid' }, h('table.sheet', null,
      h('thead', null,
        h('tr', null, h('th.name'), h('td'), answer.groups.map(g => h('th.kind', { scope: 'colgroup', colspan: g.columns }, g.name, g.share && h('small', null, `${g.share} of the grade`)))),
        h('tr', null, h('th.name', { scope: 'col' }, 'Name'), h('th', { scope: 'col' }, 'Term grade'), record.items.map(i => h('th', { scope: 'col' }, i.name)))),
      h('tbody', null,
        h('tr.top-score', null, h('th.name', { scope: 'row' }, 'Highest possible'), h('td'), record.items.map(i => h('td', null, String(i.highest)))),
        sheet.rows.map((r, n) => h('tr', null, h('th.name', { scope: 'row' }, r.name),
          h('td.grade-cell', null, gradeCell(answer.learners.find(g => g.learnerId === r.learnerId))),
          record.items.map((item, i) => {
            const bad = ui.bad[`${record.id}-${r.learnerId}-${i}`];
            return h('td', null, h('input', {
              id: `score-${n}-${i}`, inputmode: 'decimal', autocomplete: 'off', 'aria-label': `${item.name}, ${r.name}`, 'aria-invalid': bad ? 'true' : null,
              value: bad?.text ?? record.scores[r.learnerId]?.[i] ?? '', onchange: e => change(r, i, e), onkeydown: keys(n, i), onfocus: e => e.target.select(),
            }));
          }))))));
  }

  /* The same three parts, in the same order, as on the staff screen. */
  const SEVERITIES = [
    ['Error', 'Do these first', 'The records contradict each other, or break a rule. An auditor would refuse these.'],
    ['Warning', 'Then look at these', 'Each one may be right. A person has to look.'],
    ['Info', 'Good to know', 'Nothing to correct by itself. Some are dates to watch, or say what could not be checked.'],
  ];
  const LOOK_ALIKE = ['VCH-MAYBE-SAME-CHILD', 'VCH-PROBABLE-DUPLICATE'];
  const say = text => text.replace(/\b\d{4}-\d{2}-\d{2}\b/g, shortDate).replace(/\bPHP (?=-?\d)/g, '₱');
  function voucherFindings(report) {
    const mistakes = report.findings.filter(f => f.severity !== 'Info').length;
    const compared = () => { ui.planted = 'two-children'; draw(); $('findings').focus(); };
    const one = f => h('article.finding.' + f.severity, { 'data-code': f.code },
      h('p', null, h('b', null, say(f.problem))),
      h('dl', null,
        h('dt', null, 'What it saw'), h('dd', null, say(f.evidence)),
        h('dt', null, 'What to do'), h('dd', null, say(f.action)),
        f.restsOn && [h('dt', null, 'Rests on'), h('dd', null, f.restsOn)]),
      LOOK_ALIKE.includes(f.code) && h('p', null, h('button', { id: 'two-children', type: 'button', onclick: compared }, 'Two different children, checked')));
    return h('section', null,
      h('h3', { id: 'findings', tabindex: -1 }, mistakes ? count(mistakes, 'finding') : 'No mistakes found'),
      SEVERITIES.map(([severity, title, help]) => {
        const here = report.findings.filter(f => f.severity === severity);
        return here.length > 0 && h('section', { 'data-severity': severity }, h('h4', null, h('b', null, title)), h('p.hint', null, help),
          [...new Set(here.map(f => f.group))].map(g => {
            const found = here.filter(f => f.group === g);
            return h('div.group-of', null, h('h5', null, `${g} (${found.length})`), found.map(one));
          }));
      }));
  }

  function voucherTable(report) {
    return [h('table.stack', { id: 'bill' }, h('caption', null, report.bill),
      h('thead', null, h('tr', null, h('th', { scope: 'col' }, 'Name'), h('th', { scope: 'col' }, 'Certificate'), h('th.num', { scope: 'col' }, 'Billed'), h('th.num', { scope: 'col' }, 'On the account'), report.received && h('th.num', { scope: 'col' }, 'Received'))),
      h('tbody', null, report.rows.map(v => h('tr', null, h('th', { scope: 'row' }, v.name, h('small', null, v.id)),
        h('td', { 'data-l': 'Certificate' }, v.certificate), h('td.num', { 'data-l': 'Billed' }, v.amount), h('td.num', { 'data-l': 'On account' }, v.credited), report.received && h('td.num', { 'data-l': 'Received' }, v.received ?? 'None')))),
      h('tfoot', null, h('tr', null, h('th', { scope: 'row', colspan: 2 }, 'Total billed'), h('td.num', null, report.total), h('td.wide-only', null), report.received && h('td.num', { id: 'bill-received', 'data-l': 'Received' }, report.received)))),
    h('p.hint', null, `The amount and the billing cut-off, ${report.cutOff}, are made up for this page.`)];
  }

  /* Putting it on screen. */
  function drawBar() {
    $('bar').hidden = !state;
    $('last').textContent = ui.last;
    $('undo').disabled = past.length === 0;
  }

  function drawTabs() {
    $('tabs').replaceChildren(...TABS.map(([id, text]) => h('a', { href: '#' + id, 'aria-current': id === current() ? 'page' : null }, text)));
    const tab = $('tabs').querySelector('[aria-current]');
    $('tabs').scrollLeft = tab.offsetLeft - ($('tabs').clientWidth - tab.offsetWidth) / 2;
  }

  const loading = $('loading');
  function draw() {
    drawBar();
    const tab = current();
    if (!rules && !NO_RULES_NEEDED.includes(tab)) { $('view').replaceChildren(failed ?? loading); return; }
    const active = document.activeElement?.id;
    const scrolls = [...document.querySelectorAll('.scroll')].map(s => [s.id, s.scrollLeft]);
    $('view').replaceChildren(...views[tab]().flat().filter(Boolean));
    drawBar();
    for (const [id, left] of scrolls) if ($(id)) $(id).scrollLeft = left;
    if (active && active !== 'view') $(active)?.focus({ preventScroll: true });
  }

  function open() {
    drawTabs();
    draw();
    scrollTo(0, 0);
    if (document.activeElement?.closest?.('#tabs, #view')) return;
    $('view').focus({ preventScroll: true });
  }

  addEventListener('hashchange', open);
  $('undo').addEventListener('click', () => {
    if (!past.length) return;
    state = JSON.parse(past.pop());
    ui.last = 'Undone. ' + (past.length ? `${count(past.length, 'earlier change')} can still be undone.` : 'You are back at the start.');
    ui.bad = {}; ui.voiding = null; errors = {};
    draw();
  });
  $('restart').addEventListener('click', () => {
    remember('Started over with the sample class. Press Undo to go back.');
    state = ask('SampleSchool');
    ui = { ...ui, learner: 'learner-6', day: null, draft: { ...BLANK }, pay: { ...NO_PAYMENT }, voiding: null, lrns: {}, planted: '', checked: false, through: 1, noRecords: false, bad: {}, done: {} };
    errors = {}; picked = null; filled = null;
    draw();
  });

  const megabytes = n => (n / 1e6).toFixed(1);
  async function start(kept) {
    if (kept?.ui) { ui = { ...ui, ...kept.ui }; past = kept.past ?? []; }
    drawTabs();
    draw();
    try {
      rules = await window.startRules((done, all) => {
        $('progress')?.setAttribute('value', done / all);
        const line = $('progress-text');
        if (line) line.textContent = done < all ? `${megabytes(done)} of ${megabytes(all)} MB downloaded.` : 'Downloaded. Starting up.';
      });
      const fresh = ask('SampleSchool');
      if (kept?.state && kept.state.version !== fresh.version) past = [];
      state = kept?.state?.version === fresh.version ? kept.state : fresh;
      $('about').replaceChildren(sectionName() + ', ', h('span.whole', null, `school year ${state.section.schoolYear}-${state.section.schoolYear + 1}`));
    } catch (error) {
      console.error(error);
      failed = h('div.note.bad', null, h('p', null, h('b', null, 'The school office could not open.')), h('p', null, 'Check your connection, then try again. "What I need" still works.'),
        h('div.actions', null, h('button', { type: 'button', onclick: () => location.reload() }, 'Try again')));
    }
    draw();
  }

  // Resolves late or to null. The button shows up only when saving can work.
  window.claude?.use?.('downloads').then(found => { downloads = found; if (found && ['forms', 'report-card'].includes(current()) && state) draw(); }, () => {});

  const hot = window.claude?.hot;
  hot?.snapshot?.(() => state && { state, ui, past: past.slice(-5) });
  if (hot?.ready) hot.ready(start); else start(hot?.data);
}
