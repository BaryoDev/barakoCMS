// Business days are plain YYYY-MM-DD text. They are counted in UTC so that no device clock or time zone can shift one.
const DAY = 86400000;
const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
// Manila has been UTC+8 without daylight saving since 1978.
const MANILA = 8 * 3600000;

export function isDay(text) {
  if (typeof text !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(text)) return false;
  const at = Date.parse(`${text}T00:00:00Z`);
  return !Number.isNaN(at) && new Date(at).toISOString().slice(0, 10) === text;
}

const utc = (day) => {
  if (!isDay(day)) throw new RangeError(`Not a day: ${day}`);
  return Date.parse(`${day}T00:00:00Z`);
};

export const dayOf = (instant) => new Date(new Date(instant).getTime() + MANILA).toISOString().slice(0, 10);
export const today = (now = new Date()) => dayOf(now);
export const addDays = (day, count) => new Date(utc(day) + count * DAY).toISOString().slice(0, 10);
export const daysBetween = (from, to) => Math.round((utc(to) - utc(from)) / DAY);
export const weekdayOf = (day) => new Date(utc(day)).getUTCDay();
export const isWeekend = (day) => [0, 6].includes(weekdayOf(day));
export const monthStart = (day) => `${day.slice(0, 7)}-01`;

export function eachDay(from, to) {
  const count = daysBetween(from, to);
  return count < 0 ? [] : Array.from({ length: count + 1 }, (_, i) => addDays(from, i));
}

export function showDate(day, style = 'long') {
  if (!isDay(day)) return '';
  const [year, month, date] = day.split('-').map(Number);
  const short = `${date} ${MONTHS[month - 1]}`;
  if (style === 'short') return short;
  if (style === 'plain') return `${short} ${year}`;
  return `${WEEKDAYS[weekdayOf(day)]} ${short} ${year}`;
}

export function showTime(instant, style = 'both') {
  const at = new Date(instant ?? NaN);
  if (Number.isNaN(at.getTime())) return '';
  const local = new Date(at.getTime() + MANILA);
  const hours = local.getUTCHours();
  const clock = `${hours % 12 || 12}:${String(local.getUTCMinutes()).padStart(2, '0')} ${hours < 12 ? 'AM' : 'PM'}`;
  return style === 'time' ? clock : `${showDate(dayOf(at), 'short')}, ${clock}`;
}

/** The time in the shop as a spreadsheet reads it, "2026-12-25 18:00". */
export function stampOf(instant) {
  const at = new Date(instant ?? NaN);
  return Number.isNaN(at.getTime()) ? '' : new Date(at.getTime() + MANILA).toISOString().slice(0, 16).replace('T', ' ');
}

export const weekdayName = (day) => WEEKDAYS[weekdayOf(day)];

export function datePresets(day) {
  const monday = addDays(day, -((weekdayOf(day) + 6) % 7));
  const lastMonthEnd = addDays(monthStart(day), -1);
  return [
    { id: 'today', label: 'Today', from: day, to: day },
    { id: 'yesterday', label: 'Yesterday', from: addDays(day, -1), to: addDays(day, -1) },
    { id: 'week', label: 'This week', from: monday, to: day },
    { id: 'month', label: 'This month', from: monthStart(day), to: day },
    { id: 'last-month', label: 'Last month', from: monthStart(lastMonthEnd), to: lastMonthEnd },
  ];
}
