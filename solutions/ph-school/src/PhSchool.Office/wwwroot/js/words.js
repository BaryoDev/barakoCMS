// Money is counted in whole centavos. The server sends pesos with at most two decimals.
export const centavos = pesos => Math.round(pesos * 100);

const grouped = whole => String(whole).replace(/\B(?=(\d{3})+(?!\d))/g, ',');

export function peso(amount) {
  const c = centavos(amount);
  const size = Math.abs(c);
  return `${c < 0 ? '-' : ''}₱${grouped(Math.floor(size / 100))}.${String(size % 100).padStart(2, '0')}`;
}

export const sumOf = amounts => amounts.reduce((sum, a) => sum + centavos(a), 0) / 100;

// "2,000.50" as pesos, or null when it is not an amount. More than two decimals is refused, never rounded.
export function readPesos(text) {
  const clean = String(text ?? '').trim().replace(/^₱\s*/, '');
  if (!/^(\d{1,3}(,\d{3})+|\d{1,12})(\.\d{1,2})?$/.test(clean)) return null;
  return Number(clean.replaceAll(',', ''));
}

export const readNumber = text => /^\d{1,7}(\.\d{1,4})?$/.test(String(text).trim()) ? Number(text) : null;

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
const WEEKDAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
const parts = date => String(date).slice(0, 10).split('-').map(Number);

export const shortDate = date => { if (!date) return null; const [y, m, d] = parts(date); return `${d} ${MONTHS[m - 1].slice(0, 3)} ${y}`; };
export const longDate = date => {
  const [y, m, d] = parts(date);
  return `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]}, ${d} ${MONTHS[m - 1]} ${y}`;
};
export const monthName = month => { const [y, m] = month.split('-').map(Number); return `${MONTHS[m - 1]} ${y}`; };
export const dayAfter = (date, n) => { const [y, m, d] = parts(date); return new Date(Date.UTC(y, m - 1, d + n)).toISOString().slice(0, 10); };

// The school's day, whatever the clock of this computer is set to.
const manila = new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Manila', year: 'numeric', month: '2-digit', day: '2-digit' });
export const dayOf = moment => manila.format(new Date(moment));
export const today = () => dayOf(Date.now());

export const grade = level => Number(level) === 0 ? 'Kindergarten' : `Grade ${level}`;
export const GRADES = Array.from({ length: 13 }, (_, i) => [String(i), grade(i)]);
export const yearName = start => `${start}-${Number(start) + 1}`;
export const count = (n, one, many = one + 's') => `${n} ${n === 1 ? one : many}`;
export const plainWords = code => { const text = String(code ?? '').replaceAll('-', ' '); return text.charAt(0).toUpperCase() + text.slice(1); };
export const spaced = name => { const text = name.replace(/([a-z])([A-Z])/g, (_, a, b) => `${a} ${b.toLowerCase()}`); return text.charAt(0).toUpperCase() + text.slice(1); };

const STATUS = {
  Applied: ['Applied, fees not charged yet', 'wait'], Assessed: ['Fees charged, not enrolled yet', 'wait'], Enrolled: ['Enrolled', 'good'],
  Completed: ['Completed the year', 'good'], Moved: ['In another section now', 'off'], TransferredOut: ['Transferred out', 'off'], Dropped: ['Dropped', 'off'], Cancelled: ['Cancelled', 'off'],
};
export const statusWords = status => STATUS[status]?.[0] ?? status;
export const statusKind = status => STATUS[status]?.[1] ?? 'off';

const letters = new Intl.Collator('fil', { sensitivity: 'base' });
export const byName = (a, b) => letters.compare(a, b);

export const sectionName = s => s ? `${grade(s.GradeLevel)} ${s.Name}` : 'No section';

// What tells two records of one name apart when nothing else does. The page of a learner shows it.
export const recordCode = id => `record ${String(id).slice(-4)}`;

/*
 * A name for each row by its id. Where rows have the same name, something is added that differs: the first of
 * `hints` that every one of them has and no two share, or else the code of the record.
 */
export function ownNames(rows, name, hints = []) {
  const same = new Map();
  for (const row of rows) {
    const key = name(row).trim().toLowerCase();
    if (same.has(key)) same.get(key).push(row); else same.set(key, [row]);
  }
  const names = new Map();
  for (const group of same.values()) {
    const hint = [...hints, row => recordCode(row.id)].find(h => group.every(h) && new Set(group.map(h)).size === group.length);
    for (const row of group) names.set(row.id, group.length === 1 || !hint ? name(row) : `${name(row)} (${hint(row)})`);
  }
  return names;
}

// Why a day looks mistyped, or nothing. Enrolment opens before the first day of class, and people pay then.
export function oddDay(day, year) {
  const now = today();
  const from = year?.EnrolmentOpensOn ?? year?.StartsOn;
  return [
    day > now && `It is after today, ${shortDate(now)}.`,
    year && ((from && day < from) || (year.EndsOn && day > year.EndsOn)) && `It is not in school year ${yearName(year.StartYear)}.`,
  ].filter(Boolean).join(' ');
}

// "First term" is "the first term" in a sentence, and "Term 1" stays "term 1".
export const theTerm = term => `${/^term\b/i.test(term.Name) ? '' : 'the '}${term.Name.toLowerCase()}`;
export const capital = text => text.charAt(0).toUpperCase() + text.slice(1);
