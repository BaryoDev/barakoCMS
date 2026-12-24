import { saveCells } from '../cells.js';
import { askWhy, standing } from '../clearing.js';
import { button, done, figure, fill, h, mainButton, message, select, top } from '../dom.js';
import { all, kept, sectionList } from '../records.js';
import { count, dayAfter, longDate, sectionName, statusWords, today, yearName } from '../words.js';
import { changed, mayLeave, settled } from '../work.js';

const UNSAVED = 'attendance';
const MARKS = [['present', 'Present'], ['late', 'Late'], ['absent', 'Absent']];

export const mySections = async office => (await kept('section', { SchoolYear: office.year.id }))
  .filter(s => !office.me.isTeacher || s.Adviser === office.me.userId)
  .sort((a, b) => a.GradeLevel - b.GradeLevel || (a.Name < b.Name ? -1 : 1));

async function draw(office) {
  if (!office.year) return [top('Attendance', 'There is no school year yet.')];
  const sections = await mySections(office);
  if (!sections.length) return [top('Attendance'), h('p.note', null, office.me.isTeacher
    ? 'You are not the adviser of a section in this school year. Only the adviser takes attendance. The registrar can set you as the adviser.' : 'There is no section yet. Add one under School set-up.')];
  const page = { office, sections, section: sections[0], day: today(), box: h('div', { id: 'day-list' }) };
  const move = change => { if (!mayLeave()) { chooser.value = page.section.id; day.value = page.day; return; } settled(UNSAVED); Object.assign(page, change); day.value = page.day; drawDay(page); };
  const chooser = select(sections.map(s => [s.id, sectionName(s)]), page.section.id, { id: 'section', onchange: e => move({ section: sections.find(s => s.id === e.target.value) }) });
  const day = h('input', { id: 'day', type: 'date', value: page.day, onchange: e => { if (e.target.value) move({ day: e.target.value }); } });
  await drawDay(page);
  return [
    top('Attendance', 'One day of one section. Nothing is saved until you press Save.'),
    h('div.entry.space-below', null, h('div', null, h('label', { for: 'section' }, 'Section'), chooser), h('div', null, h('label', { for: 'day' }, 'Day'), day),
      h('div.actions.level', null, button('Day before', () => move({ day: dayAfter(page.day, -1) })), button('Day after', () => move({ day: dayAfter(page.day, 1) })))),
    page.box,
  ];
}

const valueOf = row => row.Cleared ? '' : `${row.Mark}|${row.Remarks ?? ''}`;

async function drawDay(page) {
  const { office, section, day, box } = page;
  const load = () => all('attendance-day', { Section: section.id, Day: day });
  const [members, found] = await Promise.all([sectionList(section.id), load()]);
  const marks = standing(found);
  if (page.section !== section || page.day !== day) return;
  const were = new Map(marks.map(m => [m.Enrolment, m]));
  const there = l => l.enrolledOn && l.enrolledOn <= day && (l.status === 'Moved' ? day < l.leftOn : !(l.leftOn && l.leftOn < day));
  // A mark can stand here for somebody the list of the section does not name any more.
  const gone = marks.filter(m => !members.some(l => l.enrolmentId === m.Enrolment)).map(m => ({ enrolmentId: m.Enrolment, displayName: 'A learner who is no longer on the list of this section', status: 'Enrolled', gone: true }));
  const rows = [...members.filter(l => there(l) || were.has(l.enrolmentId)), ...gone]
    .map(l => ({ id: l.enrolmentId, name: l.displayName, state: l.status, gone: l.gone, mark: were.get(l.enrolmentId)?.Mark ?? '', remarks: were.get(l.enrolmentId)?.Remarks ?? '' }));
  const mayMark = office.me.creates('attendance-day') && section.Adviser === office.me.userId;
  const saved = new Map(rows.map(r => [r.id, r.mark && `${r.mark}|${r.remarks}`]));
  const now = r => r.mark && `${r.mark}|${r.remarks.trim()}`;
  const figures = h('dl.figures', { id: 'counts' });
  const outcome = h('div', { id: 'outcome' });
  const go = mainButton('', save, { id: 'save-day' });

  const showCounts = () => {
    fill(figures, [...MARKS, ['', 'Not marked']].map(([mark, text]) => figure(text, String(rows.filter(r => r.mark === mark).length), { 'data-count': mark || 'none' })));
    const n = rows.filter(r => now(r) !== saved.get(r.id)).length;
    go.textContent = n ? `Save ${count(n, 'mark')}` : 'Every mark is saved';
    go.disabled = n === 0;
    if (n) changed(UNSAVED); else settled(UNSAVED);
  };

  const paint = r => {
    for (const b of r.node.querySelectorAll('.mark button')) b.setAttribute('aria-pressed', String(b.dataset.mark === r.mark));
    r.note.hidden = !r.mark || (r.mark === 'present' && !r.remarks);
  };
  const line = r => {
    r.note = h('input', { value: r.remarks, maxlength: 300, placeholder: 'Remark, if any', 'aria-label': `Remark for ${r.name}`, oninput: e => { r.remarks = e.target.value; showCounts(); } });
    r.node = h('li', { 'data-enrolment': r.id }, h('span.name', null, r.name, r.state !== 'Enrolled' && h('small', null, statusWords(r.state))),
      mayMark && !r.gone ? h('div.with-note', null, r.note, h('div.mark', { role: 'group', 'aria-label': r.name }, MARKS.map(([mark, text]) => h('button', {
        type: 'button', class: mark === 'absent' ? 'a' : null, 'data-mark': mark, onclick: () => { r.mark = r.mark === mark ? '' : mark; paint(r); showCounts(); },
      }, text)))) : h('span', null, MARKS.find(m => m[0] === r.mark)?.[1] ?? 'Not marked', r.remarks && h('small', null, r.remarks)));
    if (mayMark && !r.gone) paint(r);
    return r.node;
  };

  async function save() {
    const changing = rows.filter(r => now(r) !== saved.get(r.id));
    const emptied = changing.filter(r => !r.mark);
    if (emptied.length === changing.length) { askAbout(emptied); return; }
    const changes = new Map(changing.filter(r => r.mark).map(r => [r.id, {
      was: saved.get(r.id), now: now(r), data: { Enrolment: r.id, Section: section.id, Day: day, Mark: r.mark, Remarks: r.remarks.trim() || undefined },
    }]));
    go.disabled = true;
    let news;
    try {
      const answer = await saveCells({ type: 'attendance-day', load, nameOf: m => m.Enrolment, valueOf, changes });
      for (const [id, value] of answer.saved) saved.set(id, value);
      for (const [id, { was }] of answer.problems) if (was !== undefined) saved.set(id, was);
      const wrong = [...answer.problems].map(([id, p]) => `${rows.find(r => r.id === id).name}: ${p.text}`);
      news = wrong.length ? message(`${count(answer.saved.size, 'mark')} saved, ${wrong.length} not saved`, wrong) : done(`${count(answer.saved.size, 'mark')} saved for ${longDate(day)}.`);
    } catch (problem) {
      if (!problem.reasons) throw problem;
      news = message('No mark was saved', problem.reasons.map(r => r.text));
    }
    fill(outcome, news);
    news.focus();
    showCounts();
    if (emptied.length) askAbout(emptied, news);
  }

  function askAbout(emptied, news) {
    const partsOf = id => { const [mark, ...remarks] = saved.get(id).split('|'); return { mark, remarks: remarks.join('|') }; };
    const why = askWhy({
      type: 'attendance-day', path: 'attendance', one: 'mark',
      cells: emptied.map(r => ({ name: r.id, text: `${r.name}: ${MARKS.find(m => m[0] === partsOf(r.id).mark)[1]}`, was: saved.get(r.id), where: { Enrolment: r.id, Day: day }, valueOf })),
      cancel: () => { for (const r of emptied) { Object.assign(r, partsOf(r.id)); r.note.value = r.remarks; paint(r); } fill(outcome); showCounts(); },
      after(taken, problems) {
        for (const id of taken) { const r = rows.find(x => x.id === id); saved.set(id, ''); r.remarks = r.note.value = ''; }
        for (const [id, { was }] of problems) if (was !== undefined) saved.set(id, was);
        const wrong = [...problems].map(([id, p]) => `${rows.find(r => r.id === id).name}: ${p.text}`);
        const told = wrong.length ? message(`${count(taken.length, 'mark')} taken back, ${wrong.length} not`, wrong) : done(`${count(taken.length, 'mark')} taken back for ${longDate(day)}.`);
        fill(outcome, told);
        told.focus();
        showCounts();
      },
    });
    fill(outcome, news, why);
    why.querySelector('textarea').focus();
  }

  const { StartsOn, EndsOn } = office.year;
  const outside = (StartsOn && day < StartsOn) || (EndsOn && day > EndsOn);
  fill(box, h('h3', null, longDate(day)),
    outside && h('p.note', null, `This day is outside ${yearName(office.year.StartYear)}.`),
    rows.length === 0 ? h('p.hint', { id: 'nobody' }, 'Nobody was enrolled in this section on this day.') : [
      figures,
      mayMark && h('p.actions.space-below', null, button('Mark the others present', () => { for (const r of rows.filter(x => !x.mark)) { r.mark = 'present'; paint(r); } showCounts(); }, { id: 'rest-present' })),
      h('ul.roll', { id: 'roll' }, rows.map(line)),
      mayMark && h('p.hint', null, 'Press a mark once more to take it back.'), outcome, mayMark ? h('div.actions.bar-below', null, go) : h('p.hint', null, 'Only the adviser of this section can mark attendance.'),
    ]);
  showCounts();
}

export const attendance = { id: 'attendance', label: 'Attendance', shows: me => me.reads('attendance-day') && me.can('read_class_list'), draw };
