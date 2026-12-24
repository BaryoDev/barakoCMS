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
export const today = () => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Manila', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());

export const grade = level => Number(level) === 0 ? 'Kindergarten' : `Grade ${level}`;
export const GRADES = Array.from({ length: 13 }, (_, i) => [String(i), grade(i)]);
export const yearName = start => `${start}-${Number(start) + 1}`;
export const count = (n, one, many = one + 's') => `${n} ${n === 1 ? one : many}`;
export const plainWords = code => { const text = String(code ?? '').replaceAll('-', ' '); return text.charAt(0).toUpperCase() + text.slice(1); };
export const spaced = name => { const text = name.replace(/([a-z])([A-Z])/g, (_, a, b) => `${a} ${b.toLowerCase()}`); return text.charAt(0).toUpperCase() + text.slice(1); };

const STATUS = {
  Applied: ['Applied, fees not charged yet', 'wait'], Assessed: ['Fees charged, not enrolled yet', 'wait'], Enrolled: ['Enrolled', 'good'],
  Completed: ['Completed the year', 'good'], TransferredOut: ['Transferred out', 'off'], Dropped: ['Dropped', 'off'], Cancelled: ['Cancelled', 'off'],
};
export const statusWords = status => STATUS[status]?.[0] ?? status;
export const statusKind = status => STATUS[status]?.[1] ?? 'off';

const letters = new Intl.Collator('fil', { sensitivity: 'base' });
export const byName = (a, b) => letters.compare(a, b);
