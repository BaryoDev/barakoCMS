import { Refused, answerCode, get, lock, signIn, signOut, stillUsed } from './api.js';
import { $, button, fill, h } from './dom.js';
import { form } from './form.js';
import { forgetAll } from './work.js';

const LAST_SCHOOL = 'school-office-school';
const IDLE_MINUTES = 20;

// The short name of the school is the only thing kept on this computer. It says nothing about a child.
const lastSchool = () => { try { return localStorage.getItem(LAST_SCHOOL) ?? ''; } catch { return ''; } };
const rememberSchool = school => { try { localStorage.setItem(LAST_SCHOOL, school); } catch { /* Private windows may refuse. */ } };

// Draws the sign-in and settles when somebody is signed in.
function askFor(place, { fixed, title, text, more }) {
  return new Promise(finish => {
    const first = () => {
      const entry = form({
        fields: [
          !fixed && { name: 'school', label: 'Short name of the school', value: lastSchool(), required: true, autocomplete: 'organization', hint: 'For example sample-one. The person who set up the system knows it.' },
          { name: 'username', label: 'Your sign-in name', value: fixed?.username, required: true, autocomplete: 'username' },
          { name: 'password', label: 'Password', type: 'password', required: true, autocomplete: 'current-password' },
        ],
        action: 'Sign in',
        async save({ school, username, password }) {
          const handle = (fixed?.school ?? school).toLowerCase();
          try {
            const answer = await signIn(handle, username, password);
            if (answer.requiresMfa) { second(handle, answer.mfaChallengeToken); return; }
            if (!answer.token) throw new Refused(400, [{ text: answer.message ?? 'This account needs a step this page does not have. Ask whoever looks after the system.' }]);
          } catch (problem) {
            if (problem.status === 401) throw new Refused(401, [{ text: 'The school, the name or the password is not right. Check all three. After many wrong tries an account is closed for a while.' }]);
            throw problem;
          }
          if (!fixed) rememberSchool(handle);
          finish();
        },
      });
      fill(place, h('div.wide.narrow', null, h('h2', { class: 'space-below' }, title), text && h('p', { class: 'space-below' }, text), entry, more));
      (fixed || lastSchool() ? entry.box(fixed ? 'password' : 'username') : entry.box('school')).focus();
    };
    const second = (school, challenge) => {
      const entry = form({
        fields: [{ name: 'code', label: 'Code from your authenticator app', required: true, autocomplete: 'one-time-code', inputmode: 'numeric' }],
        action: 'Go on', cancel: first,
        async save({ code }) { await answerCode(school, challenge, code.replace(/\s/g, '')); finish(); },
      });
      fill(place, h('div.wide.narrow', null, h('h2', { class: 'space-below' }, 'One more step'), entry));
      entry.box('code').focus();
    };
    first();
  });
}

export const signInPage = text => askFor($('view'), { title: 'Sign in', text });

const showWork = on => {
  $('cover').hidden = on;
  for (const id of ['folder', 'main']) { $(id).hidden = !on; }
};

let asking = null;

// Covers the page and keeps what is typed below it. Only the same person can go on.
export function signInOver(me, school, why) {
  return asking ??= (async () => {
    const from = document.activeElement;
    showWork(false);
    try {
      await askFor($('cover'), {
        fixed: { school, username: me.username }, title: 'Sign in again', text: `${why} What you typed is still here.`,
        more: h('p.space-above', null, button('Someone else is at this computer', leave)),
      });
      const now = await get('/api/me');
      if (now.userId !== me.userId) { await leave(); await new Promise(() => {}); }
    } finally {
      asking = null;
    }
    showWork(true);
    from?.focus?.();
  })();
}

export async function leave() {
  await signOut();
  forgetAll();
  // A fresh page, so nothing of this session stays in memory or can be reached with the back button.
  location.replace(location.pathname);
}

export function watchIdle(ask) {
  let last = Date.now();
  const look = () => {
    if (Date.now() - last < IDLE_MINUTES * 60_000 || asking) return;
    last = Date.now();
    lock();
    ask(`Nobody used this page for ${IDLE_MINUTES} minutes.`);
  };
  // A computer that slept wakes up with the page still open, so the first touch looks at the clock before it counts.
  const touched = () => { look(); last = Date.now(); if (!asking) stillUsed(); };
  for (const kind of ['pointerdown', 'keydown', 'scroll']) addEventListener(kind, touched, { passive: true, capture: true });
  document.addEventListener('visibilitychange', look);
  setInterval(look, 15_000);
}
