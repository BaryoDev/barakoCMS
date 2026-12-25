const STILL_HERE = 'What you typed is still here.';
// A lost answer does not say whether the server saved. The shell's run sends the same ids again, so a second try is safe.
const TRY_AGAIN = `${STILL_HERE} Try again: the same entry is not saved twice.`;

const BY_STATUS = {
  400: { title: 'Something is missing or not right', todo: 'Correct it and try again.' },
  401: { title: 'Please sign in again', todo: 'You were signed out. Sign in and try again; what you typed is still here.' },
  403: { title: 'Your role may not do this', todo: 'Ask the owner or a manager to do it, or to change your role.' },
  404: { title: 'This record is no longer there', todo: 'Go back to the list and open it again.' },
  409: { title: 'This was already taken or changed', todo: 'Look at the latest record, then choose again.' },
  413: { title: 'This is too large to save', todo: 'Save it in smaller parts.' },
  422: { title: 'The rules do not allow this', todo: 'Correct it and try again.' },
  429: { title: 'Too many requests at once', todo: 'Wait a minute, then try again.' },
};

const OFFLINE = {
  title: 'No connection', detail: 'The server could not be reached.', todo: TRY_AGAIN, retry: true,
};

// The words cover reading and saving, because nobody knows here which of the two it was.
const SLOW = {
  title: 'The server is slow and did not answer', detail: 'If you were saving, it is perhaps not saved yet.',
  todo: `${STILL_HERE} Press the same button again. Do not enter it a second time: the same entry is not saved twice.`, retry: true,
};

// Server phrases that say nothing to a cashier; the title already does.
const EMPTY_WORDS = /^(forbidden|unauthorized|not found|conflict|bad request|one or more errors occurred!?)\.?$/i;

const NO_LONGER_FITS = 'Another device saved an entry on the same record first. Sending this one again will not work: look at the record, take this out, and enter it anew if it is still right.';
export const FITS_AGAIN = 'Another device saved an entry on the same record first, so sending this one again as it is will not work. Press "Enter it again": you see what changed before anything is sent.';
const TOO_LATE = /Somebody else changed this at the same moment/;
const TAKEN = /^The rule '([^']+)' on '([^']+)' allows one entry per value/;

const fieldsOf = (typeName, ruleName, definitionOf) => definitionOf(typeName)?.uniqueness?.find((rule) => rule.name === ruleName)?.fields ?? [];

/** Whether the server refused an entry because somebody else wrote on the same account first. The same entry can then never be saved. */
export function isPlaceTaken(message, definitionOf = () => null) {
  if (TOO_LATE.test(message ?? '')) return true;
  const [found, ruleName, typeName] = TAKEN.exec(message ?? '') ?? [];
  return Boolean(found) && fieldsOf(typeName, ruleName, definitionOf).some((name) => name.endsWith('Seq'));
}

/** What a refusal says to the person at the counter. definitionOf(type) lets it name the fields of a rule that allows a value once. */
export function refusalWords(message, definitionOf = () => null) {
  if (isPlaceTaken(message, definitionOf)) return NO_LONGER_FITS;
  const [found, ruleName, typeName] = TAKEN.exec(message ?? '') ?? [];
  if (!found) return message;
  const type = definitionOf(typeName);
  const fields = fieldsOf(typeName, ruleName, definitionOf);
  const named = fields.map((name) => (type.fields.find((field) => field.name === name)?.displayName ?? name).toLowerCase()).join(' and ');
  return `Another entry already has the same ${named || 'value'}. Correct that one first, or take this out and enter it anew.`;
}

function plainDetail(message) {
  const text = String(refusalWords(message) ?? '').trim();
  if (!text || EMPTY_WORDS.test(text) || /^[<{[]/.test(text)) return '';
  return text.length > 300 ? `${text.slice(0, 297)}...` : text;
}

// Nobody knows yet whether the server saved: no answer, or an answer from something in between.
export const isUncertain = (error) => isNetwork(error) || Number(error?.status) >= 500;

const isNetwork = (error) => error?.offline === true || error?.status === 0 || (error?.name === 'TypeError' && /fetch|network|load failed/i.test(error.message ?? ''));

export function errorText(error) {
  if (typeof error === 'string') return { title: error, detail: '', todo: '', retry: false };
  // The suite's own commands already say in full what is missing.
  if (error?.name === 'CommandError') return { title: error.message, detail: '', todo: '', retry: false };
  const status = Number(error?.status) || null;
  if (status >= 500 || error?.cause?.name === 'TimeoutError') return { ...SLOW };
  if (isNetwork(error)) return { ...OFFLINE };
  if (error?.cutOff) return { title: 'There is too much to read at once', detail: plainDetail(error.message), todo: '', retry: false };
  const detail = plainDetail(error?.message);
  const known = BY_STATUS[status];
  if (known) return { ...known, detail, retry: status === 429 };
  return { title: 'That did not work', detail, todo: STILL_HERE, retry: true };
}
