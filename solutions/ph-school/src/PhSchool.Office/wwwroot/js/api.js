import { count, spaced } from './words.js';

// The refresh token stays in this tab's sessionStorage, so a reload does not sign the person out and
// two people can work in two tabs. The access token is only ever in memory. Neither goes in a URL.
// A browser that opens its last tabs again brings sessionStorage back, so the time of the last use stands
// with the token, and after a few minutes away the password is asked again.
const KEPT = 'school-office';
const AWAY = 5 * 60_000;
let kept = JSON.parse(sessionStorage.getItem(KEPT) ?? 'null');
let access = null;
let refreshing = null;
let askAgain = null;
let releaseTab = null;

export const signedInSchool = () => kept?.school ?? null;
export const onSignInNeeded = ask => { askAgain = ask; };

export class Refused extends Error {
  constructor(status, reasons, { answer = null, text = '', title } = {}) { super(reasons[0]?.text ?? 'Refused'); Object.assign(this, { status, reasons, answer, text, title }); }
}

const keep = value => {
  kept = value;
  if (value) sessionStorage.setItem(KEPT, JSON.stringify(value)); else sessionStorage.removeItem(KEPT);
};

const useTokens = (school, answer) => {
  access = { token: answer.token, until: Date.parse(answer.expiry) };
  keep({ school, refresh: answer.refreshToken, tab: kept?.tab ?? newId(), used: Date.now() });
};

export const stillUsed = () => { if (kept && Date.now() - kept.used > 10_000) keep({ ...kept, used: Date.now() }); };
const wasUsedJustNow = () => { const away = Date.now() - kept.used; return away >= 0 && away < AWAY; };

export function newId() {
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 15) | 64;
  b[8] = (b[8] & 63) | 128;
  const x = Array.from(b, n => n.toString(16).padStart(2, '0')).join('');
  return `${x.slice(0, 8)}-${x.slice(8, 12)}-${x.slice(12, 16)}-${x.slice(16, 20)}-${x.slice(20)}`;
}

// A duplicated tab copies sessionStorage, and two tabs spending one refresh token would sign both out.
// The tab that holds the lock goes on; the copy has to sign in for itself.
export async function claimTab() {
  if (kept && (!kept.refresh || !wasUsedJustNow())) await signOut();
  if (!kept || !navigator.locks) return;
  for (let tries = 0; tries < 8; tries++) {
    if (await holdTab()) return;
    await new Promise(next => setTimeout(next, 125));
  }
  keep(null);
}

const holdTab = () => new Promise(answer => {
  navigator.locks.request(`school-office:${kept.tab}`, { ifAvailable: true }, lock => {
    answer(lock !== null);
    return lock && new Promise(release => { releaseTab = release; });
  });
});

const unanswered = () => new Refused(0, [{ text: 'The school server did not answer, so nobody knows yet whether it was saved. What you typed is still here. Check the connection, then press the same button again. It will not be saved twice.' }]);

// Requests that take long, since the server can also let one wait without a word.
const SLOW = 4000;
const late = new Set();
let quietUntil = 0;
let tellBusy = () => {};
export const onOfficeBusy = tell => { tellBusy = () => tell(Math.max(0, Math.ceil((quietUntil - Date.now()) / 1000)), late.size > 0); };

const send = async (method, path, { body, type, school, token, headers } = {}) => {
  const mine = {};
  const slow = setTimeout(() => { late.add(mine); tellBusy(); }, SLOW);
  try {
    return await fetch(path, {
      method, cache: 'no-store', redirect: 'error', body,
      headers: {
        ...(type && { 'Content-Type': type }), ...(school && { 'X-Tenant': school }),
        ...(token && { Authorization: `Bearer ${token}` }), ...headers,
      },
    });
  } catch {
    throw unanswered();
  } finally {
    clearTimeout(slow);
    if (late.delete(mine)) tellBusy();
  }
};

/*
 * A whole office is one address to the server, and an address gets only so many requests a minute. When it
 * says the office is busy, everything on this page waits as long as it asks and then goes on by itself.
 * The few seconds more differ on each computer, so they do not all come back in the same moment.
 */
const LONGEST_WAIT = 150_000;

async function waitItOut() {
  for (let left; (left = quietUntil - Date.now()) > 0;) {
    tellBusy();
    await new Promise(next => setTimeout(next, Math.min(left, 1000)));
  }
  tellBusy();
}

const askedToWait = response => Number(response.headers.get('Retry-After')) || 10;

// Only for a request that changes nothing, or that carries a key by which the server knows it again.
async function patiently(request) {
  const until = Date.now() + LONGEST_WAIT;
  for (;;) {
    if (quietUntil > Date.now()) await waitItOut();
    const response = await request();
    const wait = askedToWait(response) * 1000;
    if (response.status !== 429 || Date.now() + wait > until) return response;
    quietUntil = Math.max(quietUntil, Date.now() + wait + Math.random() * 3000);
  }
}

const parsed = text => { try { return text ? JSON.parse(text) : null; } catch { return null; } };
const textOf = response => response.text().catch(() => { throw unanswered(); });
export const json = async response => parsed(await textOf(response));

const FALLBACK = {
  401: 'You are not signed in any more. Sign in again.',
  403: 'Your role may not do this. Nothing was changed. Ask the principal if you need it.',
  404: 'This is not in the records of your school.',
  409: 'Somebody else changed this at the same moment. Open it again and look before you save.',
  412: 'Somebody else changed this while you were typing. Open it again to see the newer version, then type your change once more.',
  413: 'The file is too large.',
};

// Server sentences name a field as "Field 'Last name' (LastName)". The name goes to the box, the rest is shown.
const readReason = ({ name, reason }) => {
  const field = /^Field '[^']+' \((\w+)\)/.exec(reason)?.[1] ?? /^Field '(\w+)'/.exec(reason)?.[1] ?? name;
  const text = reason
    .replace(/^Field '([^']+)' \(\w+\)/, '$1')
    .replace(/^(?:Field )?'(\w+)'/, (_, f) => spaced(f));
  return { field, text };
};

const busy = response => {
  const wait = askedToWait(response);
  return `The school server gets too many requests from this office at the moment. Nothing was changed, and what you typed is still here. Try again in ${wait > 90 ? count(Math.ceil(wait / 60), 'minute') : count(wait, 'second')}.`;
};

const refusal = async response => {
  if (response.status === 429) return new Refused(429, [{ text: busy(response) }]);
  const text = await textOf(response);
  const answer = parsed(text);
  const reasons = response.status !== 403 && response.status !== 412 && answer?.errors?.length ? answer.errors.map(readReason) : [];
  return new Refused(response.status, reasons.length ? reasons : [{ text: FALLBACK[response.status] ?? `The school server had a problem (${response.status}). Nothing you typed is lost. Try again, and tell whoever looks after the system if it goes on.` }], { answer, text });
};

export async function signIn(school, username, password) {
  const response = await send('POST', '/api/auth/login', { school, type: 'application/json', body: JSON.stringify({ username, password }) });
  if (!response.ok) throw await refusal(response);
  return finishSignIn(school, await json(response));
}

export async function answerCode(school, challengeToken, code) {
  const response = await send('POST', '/api/auth/mfa/verify', { school, type: 'application/json', body: JSON.stringify({ challengeToken, code }) });
  if (!response.ok) throw await refusal(response);
  return finishSignIn(school, await json(response));
}

function finishSignIn(school, answer) {
  if (!answer.token) return answer;
  const isNew = !kept;
  useTokens(school, answer);
  if (isNew && navigator.locks) holdTab();
  return answer;
}

const refresh = () => refreshing ??= (async () => {
  try {
    if (!kept?.refresh) return false;
    const response = await patiently(() => send('POST', '/api/auth/refresh', { school: kept.school, type: 'application/json', body: JSON.stringify({ refreshToken: kept.refresh }) }));
    if (response.status >= 500 || response.status === 429) throw await refusal(response);
    if (!response.ok) { access = null; return false; }
    useTokens(kept.school, await json(response));
    return true;
  } finally {
    refreshing = null;
  }
})();

const token = async () => {
  if (access && access.until - Date.now() > 30_000) return access.token;
  if (!await refresh()) await askAgain();
  return access.token;
};

const typeOf = file => `application/vnd.openxmlformats-officedocument.${file.name?.toLowerCase().endsWith('.docx') ? 'wordprocessingml.document' : 'spreadsheetml.sheet'}`;

/*
 * Signs in again over the page when the session has ended, and then does the same request once more.
 * `asks` says that a POST only asks something, so it may be sent again without a key.
 */
export async function call(method, path, { body, key, file, headers, asks = method === 'GET' } = {}) {
  const once = async () => {
    // First, since a sign-in on the way can be to another school.
    const bearer = await token();
    return send(method, path, {
      school: kept?.school, token: bearer,
      body: file ?? (body === undefined ? undefined : JSON.stringify(body)),
      type: file ? typeOf(file) : body === undefined ? undefined : 'application/json',
      headers: { ...(key && { 'Idempotency-Key': key }), ...headers },
    });
  };
  const request = () => asks || key ? patiently(once) : once();
  let response = await request();
  if (response.status === 401) {
    access = null;
    response = await request();
  }
  if (!response.ok) throw await refusal(response);
  return response;
}

export const get = async path => json(await call('GET', path));
export const ask = async (path, body) => json(await call('POST', path, { body, asks: true }));
export const post = async (path, body, key) => json(await call('POST', path, { body, key }));
export const put = async (path, body, key, headers) => json(await call('PUT', path, { body, key, headers }));

// Takes the session away from this tab and leaves the page as it is, so work can go on after a new sign-in.
export function lock() {
  access = null;
  if (kept) keep({ ...kept, refresh: '' });
}

export async function signOut() {
  try {
    if (kept?.refresh && !access) await refresh();
    if (access) await send('POST', '/api/auth/logout', { school: kept.school, token: access.token });
  } catch { /* The tokens are dropped here in any case. */ }
  access = null;
  keep(null);
  releaseTab?.();
}
