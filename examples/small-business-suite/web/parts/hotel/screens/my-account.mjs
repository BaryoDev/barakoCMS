import { html, Button, Screen, Panel, Stack, Facts, Form, Notice, TextInput, useEffect, useForm, useState } from '../../../shell/kit.mjs';
import { ApiStore } from '../../../engine/api-store.mjs';
import { packageDocument } from '../../../package/suite.mjs';
import { serverOf } from '../../../shell/connect.mjs';
import { storage } from '../../../shell/storage.mjs';

// Where the shell keeps the session of this page.
const SESSION = 'server-session';
const CHANGED = 'password-changed';
const NO_INTERNET = 'A password can be changed only with internet. Try again when it is back.';

const refuse = (message, field) => { throw Object.assign(new Error(message), { name: 'CommandError', field }); };
const RULES = [[/^.{12,}$/, '12 letters or more'], [/[A-Z]/, 'a capital letter'], [/[a-z]/, 'a small letter'], [/\d/, 'a digit'], [/[!@#$%^&*()_+=[{\]};:<>|./?,-]/, 'a sign such as - or !']];

function check(v) {
  const missing = RULES.filter(([rule]) => !rule.test(v.next)).map(([, words]) => words);
  return {
    next: v.next && missing.length > 0 ? `It still needs ${missing.join(', ')}.` : v.next && v.next === v.current ? 'Choose another one than the present password.' : '',
    again: v.again && v.again !== v.next ? 'The two are not the same.' : '',
  };
}

async function askServer(baseUrl, { token }, tenant, body) {
  const answer = await fetch(`${baseUrl}/api/me/password`, {
    method: 'POST', body: JSON.stringify(body), headers: { 'content-type': 'application/json', accept: 'application/json', authorization: `Bearer ${token}`, ...(tenant && { 'X-Tenant': tenant }) },
  }).catch(() => refuse(NO_INTERNET, 'current'));
  if (answer.ok) return;
  const problem = await answer.json().catch(() => ({}));
  refuse((problem.errors ?? []).map((e) => e.reason).filter(Boolean).join(' ') || 'The server did not take this password.', 'next');
}

/** Signs in once more with the present password, changes it, and carries on with a new session: the server ends every older one. False when that last sign-in failed. */
async function changePassword({ current, next }) {
  const config = await fetch('./config.json').then((answer) => answer.json()).catch(() => refuse(NO_INTERNET, 'current'));
  const kept = storage.get(SESSION);
  const baseUrl = serverOf(config);
  const made = (onSession) => new ApiStore({ baseUrl, packageDocument, tenant: kept.tenant ?? config.tenant ?? null, onSession });
  const signIn = async (store, password) => {
    const answer = await store.login(kept.user.username, password).catch((error) => (error.offline ? refuse(NO_INTERNET, 'current') : [400, 401, 403].includes(error.status) ? refuse('This is not your present password.', 'current') : Promise.reject(error)));
    if (!answer.user) refuse('This account asks for a second step to sign in. Ask the person who looks after the server.', 'current');
    return store;
  };
  const own = await signIn(made(() => {}), current);
  await askServer(baseUrl, own.session, own.tenant, { currentPassword: current, newPassword: next });
  // From here on the password is changed, whatever happens to the new sign-in.
  return made((session) => session && storage.set(SESSION, session)).login(kept.user.username, next).then(() => true, () => false);
}

export function MyAccount({ ctx }) {
  const isReal = Boolean(storage.get(SESSION)?.user);
  return html`<${Screen} title="My account" sub="Your own name and password."><${Stack}>
    <${Panel} title="You"><${Facts} items=${[['Name', ctx.user.name], ['Role', ctx.user.role], isReal && ['Sign-in name', storage.get(SESSION).user.username.replace(/@staff\.invalid$/, '')]].filter(Boolean)} /><//>
    <${Panel} title="Change your password">${isReal ? html`<${PasswordForm} />` : html`<${Notice} tone="info" title="The practice copy has no passwords">In your own business you change your password here.<//>`}<//>
  <//><//>`;
}

function PasswordForm() {
  const [isChanged] = useState(() => Boolean(storage.get(CHANGED)));
  const [isOut, setIsOut] = useState(false);
  useEffect(() => storage.remove(CHANGED), []);
  const form = useForm({
    initial: { current: '', next: '', again: '' }, check,
    // The page still holds the session that has just ended, so it starts afresh at once and says it then.
    submit: async (v) => {
      if (!await changePassword(v)) { storage.remove(SESSION); setIsOut(true); return; }
      storage.set(CHANGED, true);
      location.reload();
    },
  });
  if (isOut) return html`<${Notice} tone="good" title="Your password is changed" action=${html`<${Button} onClick=${() => location.reload()}>Sign in<//>`}>Sign in again with the new one.<//>`;
  const box = (label, name, more) => html`<${TextInput} label=${label} type="password" required ...${more} ...${form.field(name)} />`;
  return html`<${Form} form=${form} submitLabel="Change my password"><div style=${{ maxWidth: '460px' }}><${Stack}>
    ${isChanged && html`<${Notice} tone="good" title="Your password is changed">Other devices have to sign in again with the new one.<//>`}
    ${box('Present password', 'current', { autoComplete: 'current-password' })}
    ${box('New password', 'next', { autoComplete: 'new-password', hint: '12 or more, with a capital and a small letter, a digit and a sign. Three words with a number and dashes are easy to remember.' })}
    ${box('New password again', 'again', { autoComplete: 'new-password' })}
  <//></div><//>`;
}
