const MINUTE = 60_000;
const TOO_MUCH = 3 * MINUTE;

const lengthOf = (ms) => {
  const minutes = Math.round(Math.abs(ms) / MINUTE);
  const [unit, size] = [['day', 1440], ['hour', 60], ['minute', 1]].find(([, size]) => minutes >= size);
  const count = Math.round(minutes / size);
  return `${count} ${unit}${count === 1 ? '' : 's'}`;
};

/** What to tell somebody whose device keeps another time than the server, or null. ahead: milliseconds. */
export function clockWords(ahead) {
  if (ahead === null || ahead === undefined || Math.abs(ahead) <= TOO_MUCH) return null;
  return {
    title: `The clock of this device is about ${lengthOf(ahead)} ${ahead > 0 ? 'fast' : 'slow'}`,
    body: 'What you enter is written down with a wrong time, or on a wrong day. Set the date and time of the device to automatic before you go on, then open the suite again.',
  };
}
