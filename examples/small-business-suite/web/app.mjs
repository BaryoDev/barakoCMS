import { html, render } from './shell/ui.mjs';
import { App, SignIn, BootProblem } from './shell/app-shell.mjs';
import { makeRouter } from './shell/router.mjs';
import { makeRunner } from './shell/runner.mjs';
import { session, drafts } from './shell/session.mjs';
import { toasts } from './shell/notices.mjs';
import { connect } from './shell/connect.mjs';
import { keepForOffline } from './shell/offline.mjs';
import { failedParts } from './shell/device-screen.mjs';
import { parts } from './parts/index.mjs';
import { run } from './engine/run.mjs';
import './shell/setup-part.mjs';

const root = document.getElementById('app');
const show = (view) => { root.textContent = ''; render(null, root); render(view, root); };

async function readConfig() {
  try {
    const answer = await fetch('./config.json');
    return answer.ok ? await answer.json() : {};
  } catch {
    return {};
  }
}

async function loadParts() {
  const loaded = await Promise.allSettled(Object.entries(parts).map(([id, load]) => load().catch((error) => { throw Object.assign(error, { part: id }); })));
  failedParts.push(...loaded.filter((r) => r.status === 'rejected').map((r) => ({ id: r.reason.part, why: String(r.reason.message) })));
}

async function start() {
  const [config] = await Promise.all([readConfig(), loadParts()]);
  const connection = await connect(config);
  const router = makeRouter();
  const runner = makeRunner({ ctx: session.ctx, toasts, isSlow: () => connection.store.status?.slow === true, submit: (command, input, ctx) => run(connection.store, command, input, ctx) });
  const open = () => show(html`<${App} router=${router} connection=${connection} run=${runner} ctx=${session.ctx} />`);
  drafts.prune();
  if (connection.signedIn()) open();
  else show(html`<${SignIn} connection=${connection} onSignedIn=${open} />`);
  connection.onSignedOut(() => show(html`<${SignIn} connection=${connection} onSignedIn=${open} />`));
  keepForOffline(config);
}

start().catch((error) => { console.error(error); show(html`<${BootProblem} error=${error} />`); });
