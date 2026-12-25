import { html, useState, useEffect, useMemo, useRef, useErrorBoundary } from './ui.mjs';
import { Button, Notice, Panel, Stack, classes } from './layout.mjs';
import { Icon } from './icons.mjs';
import { Dialog, ConfirmHost, askConfirm } from './dialog.mjs';
import { ToastList, toasts } from './notices.mjs';
import { Choice, Select, TextInput } from './fields.mjs';
import { StatusTag, Facts } from './layout.mjs';
import { useForm, Form, useAction, useLoad, Loading } from './form.mjs';
import { visibleParts, findScreen, mayOpen } from './registry.mjs';
import { makeHash } from './router.mjs';
import { Visit, useScrollPlace } from './kept.mjs';
import { session, useSession } from './session.mjs';
import { errorText } from './errors.mjs';
import { showTime, today } from './dates.mjs';
import { clockWords } from './clock.mjs';
import { businessDayOf, closedShiftOf, lateShiftOf } from './closed-shift.mjs';
import { LateFields, LateShiftDialog, agree, lateValues, useStaff } from '../parts/shared/late-shift-dialog.mjs';
import { themeNow, setTheme } from './theme.mjs';
import { EntryPaper, TakenOut, askTakeOut } from './taken-out.mjs';
import { EnterAgainDialog } from './enter-again-dialog.mjs';

const ON_PHONE = 4;

export function statusWords({ mode, online, needsSignIn, waiting, refused, others = 0, lasting, slow = false }) {
  if (refused > 0) return { icon: 'warn', tone: 'bad', title: `${refused} not accepted`, sub: 'Needs a look', count: refused };
  if (mode === 'demo') return { icon: 'online', tone: 'good', title: 'Practice copy', sub: lasting ? 'Kept on this device' : 'Lost when this page closes' };
  if (needsSignIn) return { icon: 'lock', tone: 'wait', title: 'Sign in again', sub: `${waiting} waiting to send`, count: waiting };
  const things = `${waiting} waiting to send`;
  if (slow) return { icon: 'clock', tone: 'wait', title: waiting ? 'Not saved yet' : 'The server is slow', sub: waiting ? `${waiting} kept here, trying again` : 'It is asked again', count: waiting };
  if (!online) return { icon: 'offline', tone: 'wait', title: 'No internet', sub: waiting ? things : 'You can keep working', count: waiting };
  if (waiting) return { icon: 'clock', tone: 'wait', title: 'Sending', sub: things, count: waiting };
  if (others) return { icon: 'clock', tone: 'wait', title: 'Connected', sub: `${others} of somebody else ${others === 1 ? 'waits' : 'wait'}`, count: others };
  return { icon: 'online', tone: 'good', title: 'Connected', sub: 'Everything is sent' };
}

function StatusButton({ status, onClick, short }) {
  const words = statusWords(status);
  return html`<button type="button" onClick=${onClick} aria-label=${`${words.title}. ${words.sub}.`}>
    <${Icon} name=${words.icon} size=${22} />
    <span class="two-lines">${words.title}${!short && html`<small>${words.sub}</small>`}</span>
    ${words.count > 0 && html`<span class="waiting-count">${words.count}</span>`}
  </button>`;
}

function StatusDialog({ open, onClose, status, connection }) {
  const words = statusWords(status);
  const stuck = status.refused > 0;
  const { busy, go } = useAction();
  const startOver = async () => {
    const yes = await askConfirm({ title: 'Start the practice copy over?', body: 'Everything entered in this practice business is removed and the sample entries come back.', confirmLabel: 'Start over', danger: true });
    if (yes) await go(async () => { await connection.startOver(); toasts.good('The practice business is back as it was on the first day'); onClose(); });
  };
  return html`<${Dialog} open=${open} title=${words.title} onClose=${onClose}
    footer=${connection.startOver ? html`<${Button} danger busy=${busy} onClick=${startOver}>Start over<//>`
      : status.needsSignIn ? html`<${Button} main onClick=${() => connection.signOut({ keepTyping: true })}>Sign in<//>`
      : status.waiting > 0 && html`<${Button} main busy=${busy} onClick=${() => go(connection.sendNow)}>Send now<//>`}>
    ${status.mode === 'demo'
      ? html`<p>This is a practice copy with a made-up business. Nothing you do here reaches a real one. ${status.lasting ? 'What you enter is kept on this device only.' : 'This page may not keep anything on this device, so your entries are gone when it closes.'}</p>`
      : html`<p>${status.slow ? 'The server is slow to answer. Nothing is lost: what you entered is kept on this device, which keeps trying by itself. Do not enter it a second time. If it gets a number, that comes when it is saved.' : status.online ? 'This device reaches the server.' : 'This device cannot reach the server. Keep working: entries are kept on this device and sent in order when the internet is back.'}</p>
        ${!status.lasting && html`<${Notice} tone="wait" title="Keep this page open">This browser does not let the suite keep entries. Close the page only when everything is sent.<//>`}`}
    ${stuck && html`<${Notice} tone="bad" title="Some entries were not accepted">The server refused them after they were made here. Read why. Correct the cause and send again: it is sent as it was typed. Or take it out and type it again.<//>`}
    ${status.items?.length > 0 && html`<ul class="queue">${status.items.map((item) => html`<${QueueItem} key=${item.key} item=${item} connection=${connection} busy=${busy} go=${go} />`)}</ul>`}
    <${TakenOut} connection=${connection} changed=${status} />
  <//>`;
}

function MoveDialog({ item, from, connection, onClose }) {
  const day = businessDayOf(item.steps);
  const places = useLoad(() => connection.placesFor(day), [connection, day]);
  const { store } = connection;
  const { ctx } = session;
  const staff = useStaff(store);
  const chosen = (shift) => places.value.find((place) => place.value === shift) ?? places.value[0];
  const form = useForm({
    initial: { shift: '', reason: '', ...lateValues },
    submit: async (values) => {
      const { shift, reason } = values;
      const count = await connection.moveToShift(from, chosen(shift), { day, reason: reason.trim(), agree: agree(values, day, { store, ctx, staff: staff.value }) });
      onClose();
      toasts.good(`${count} ${count === 1 ? 'entry was' : 'entries were'} entered again`);
    },
  });
  return html`<${Dialog} open title="Enter in an open shift" onClose=${onClose}><${Loading} of=${places}>${({ value: open }) => (open.length === 0
    ? html`<${Notice} tone="wait" title="No shift is open">Open a shift, then come back here.<//>`
    : html`<${Form} form=${form} submitLabel="Enter again" onCancel=${onClose}><${Stack}>
      <p>This was made in a shift that was closed on another device. Everything on this device from that shift is entered into the shift you choose, with a note of what happened.</p>
      <p>If the money was already counted when that shift was closed, that shift shows it as over and this one will show the same amount as short.</p>
      <${Select} label="Enter them into" required options=${open} ...${form.field('shift')} value=${form.values.shift || open[0].value} />
      <${TextInput} label=${chosen(form.values.shift).late ? 'Why are they entered late?' : 'Anything to add to the note'} required=${Boolean(chosen(form.values.shift).late)} ...${form.field('reason')} />
      ${chosen(form.values.shift).late && html`<p>A shift for an earlier day needs the owner or a supervisor to agree.</p><${LateFields} ...${{ store, ctx, staff: staff.value ?? [], form }} />`}
    <//><//>`)}<//><//>`;
}

const QUEUE_TAGS = { other: ['wait', 'Waits for that person'], waiting: ['wait', 'Waiting to send'], blocked: ['wait', 'Waits for an earlier entry'], conflict: ['bad', 'Not accepted'] };

// The words with which the package refuses what an older page sends.
const OF_OLD_PAGE = /this page is older than the server/i;

function QueueItem({ item, connection, busy, go }) {
  const [tone, words] = item.status === 'waiting' && item.tried ? ['wait', 'Not saved yet'] : QUEUE_TAGS[item.status];
  const [lines, setLines] = useState([]);
  const [moving, setMoving] = useState(false);
  const [onPaper, setOnPaper] = useState(false);
  const closed = closedShiftOf(item);
  const late = lateShiftOf(item, today());
  useEffect(() => { if (item.status === 'conflict') connection.linesOf(item.steps).then(setLines, () => {}); }, [item.key, item.status]);
  const { user: { id: me } } = useSession();
  // It is sent only when its person signs in here again, and they may not come back.
  const sendAsMe = async () => {
    if (await askConfirm({ title: `Send ${item.title.toLowerCase()} in your name?`, body: `${item.user.name} made it, and it waits until they sign in here again. If they can, let them send it themselves.`, confirmLabel: 'Send it' })) await go(() => connection.retry(item.key));
  };
  const takeOut = async () => {
    const yes = await askTakeOut(connection, item);
    if (yes) await go(() => connection.discard(item.key, yes.reason));
  };
  return html`<li>
    <div class="queue-head"><strong>${item.title}</strong><${StatusTag} tone=${tone}>${words}<//></div>
    <small>${item.user.name}, ${showTime(item.at)}</small>
    ${lines.map((line, i) => html`<p key=${i}>${line}</p>`)}
    ${item.status === 'waiting' && item.tried && html`<p class="hint">The server has not said yet whether it has this. It is sent again by itself, and saved once. Do not enter it anew.</p>`}
    ${item.message && html`<p class=${item.status === 'conflict' ? 'error' : 'hint'}>${item.message}</p>`}
    ${item.status === 'conflict' && OF_OLD_PAGE.test(item.message ?? '') && html`<p class="hint">Sending it again does not help, because it is sent as the older page made it. Take it out and type it again. The new page does it right.</p>`}
    ${item.status === 'conflict' && html`<div class="row">${closed ? html`<${Button} main busy=${busy} onClick=${() => setMoving(true)}>Enter in an open shift<//>` : late ? html`<${Button} main busy=${busy} onClick=${() => setMoving(true)}>Approve this late shift<//>` : html`${item.again && html`<${Button} main busy=${busy} onClick=${() => setMoving(true)}>Enter it again<//>`}<${Button} busy=${busy} onClick=${() => go(() => connection.retry(item.key))}>Send again<//>`}<${Button} icon="print" onClick=${() => setOnPaper(true)}>Print<//><${Button} danger busy=${busy} onClick=${takeOut}>Take it out<//></div>`}
    ${item.status === 'waiting' && item.user.id !== me && html`<div class="row"><${Button} busy=${busy} onClick=${sendAsMe}>Send in your name<//>${!item.tried && html`<${Button} danger busy=${busy} onClick=${takeOut}>Take it out<//>`}</div>`}
    ${onPaper && html`<${EntryPaper} entry=${item} connection=${connection} onClose=${() => setOnPaper(false)} />`}
    ${moving && closed && html`<${MoveDialog} ...${{ item, from: closed, connection }} onClose=${() => setMoving(false)} />`}
    ${moving && item.again && html`<${EnterAgainDialog} ...${{ item, lines, connection }} onClose=${() => setMoving(false)} />`}
    ${moving && late && html`<${LateShiftDialog} ...${{ store: connection.store, ctx: session.ctx, late }} onAgreed=${(agreed) => connection.sendLateShift(item.key, late.id, agreed)} onClose=${() => setMoving(false)} />`}
  </li>`;
}

/** A menu link opens its screen fresh. Ctrl, Shift or the middle button still open it in another tab. */
const menuLink = (router, route, after) => ({
  href: makeHash(route),
  onClick: (e) => {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    if (router.menu(route)) e.preventDefault();
    after?.();
  },
});

function Menu({ open, onClose, parts, route, router }) {
  return html`<${Dialog} open=${open} title=${parts.length === 1 ? parts[0].title : 'Everything you can open'} onClose=${onClose}>
    ${parts.map((part) => html`<nav class="menu-part" key=${part.id} aria-label=${part.title}>
      ${parts.length > 1 && html`<h3><${Icon} name=${part.icon} />${part.title}</h3>`}
      ${part.screens.map((s) => html`<a key=${s.route} ...${menuLink(router, s.route, onClose)} aria-current=${s.route === route ? 'page' : undefined}>${s.title}</a>`)}
    </nav>`)}
  <//>`;
}

export function ThemeChoice() {
  const [theme, choose] = useState(themeNow());
  return html`<${Choice} label="Light or dark" value=${theme} onValue=${(next) => { setTheme(next); choose(next); }}
    options=${[{ value: 'device', label: 'Same as device' }, { value: 'light', label: 'Light' }, { value: 'dark', label: 'Dark' }]} />`;
}

function AccountDialog({ open, onClose, connection }) {
  const { user, tenant } = useSession();
  const { users, businesses, pickUser, pickBusiness, signOut } = connection;
  const { busy, go } = useAction();
  const leave = async () => {
    const { waiting, refused } = connection.status();
    const left = waiting + refused;
    if (left === 0 || await askConfirm({
      title: `Sign out with ${left} ${left === 1 ? 'entry' : 'entries'} not sent?`, confirmLabel: 'Sign out', danger: true,
      body: 'They stay on this device and are sent when you sign in here again. Only you or a supervisor can send them, and a guest\'s ID number and birth date that wait with them are removed. If you can, go where there is internet and send them first.',
    })) await signOut();
  };
  return html`<${Dialog} open=${open} title=${user.name || 'You'} onClose=${onClose}
    footer=${signOut && html`<${Button} onClick=${leave}>Sign out<//>`}>
    <${Stack}>
      <${Facts} items=${[['Role', user.role], ['Business', tenant.name]]} />
      ${users?.length > 1 && html`<${Choice} label="Work as" hint="In a real business each person signs in. Here you can look at the suite through any role." value=${user.id} onValue=${pickUser}
        options=${users.map((u) => ({ value: u.id, label: u.role, note: u.name }))} />`}
      ${businesses?.length > 1 && html`<${Select} label="Business" value=${tenant.id} disabled=${busy} onValue=${(id) => go(() => pickBusiness(id))} options=${businesses.map((b) => ({ value: b.id, label: b.name }))} />`}
      <${ThemeChoice} />
    <//>
  <//>`;
}

function ScreenHolder({ screen, given }) {
  const [error, clear] = useErrorBoundary();
  if (error) {
    return html`<${Notice} tone="bad" live title="This screen stopped working" action=${html`<${Button} onClick=${clear}>Open it again<//>`}>
      What you typed was kept if the form keeps drafts. If it stops again, tell the person who looks after the suite: ${String(error.message ?? error)}<//>`;
  }
  return html`<${screen.component} ...${given} />`;
}

function useAt(router) {
  const [at, setAt] = useState(router.current());
  useEffect(() => { setAt(router.current()); return router.subscribe(setAt); }, [router]);
  return at;
}

function useStatus(connection) {
  const [status, setStatus] = useState(connection.status());
  useEffect(() => { setStatus(connection.status()); return connection.onStatus(setStatus); }, [connection]);
  return status;
}

function useFocusOnMove(visit) {
  const first = useRef(true);
  useEffect(() => {
    if (first.current) { first.current = false; return; }
    toasts.moved();
    if (document.querySelector('dialog[open]')) return;
    const field = document.querySelector('.content [autofocus]');
    (field ?? document.querySelector('.content h1'))?.focus({ preventScroll: true });
  }, [visit]);
}

export function App({ router, connection, run, ctx }) {
  const { user, tenant } = useSession();
  const at = useAt(router);
  const status = useStatus(connection);
  const [showing, show] = useState('');
  const hide = () => show('');
  const parts = visibleParts(user.roles ?? user.role, tenant.parts);
  const route = at.route || parts[0]?.screens[0]?.route || '';
  const screen = findScreen(route);
  const part = parts.find((p) => p.id === screen?.part);
  const spare = parts.length > ON_PHONE + 1;
  const wrongClock = clockWords(status.clockAhead);
  const visit = router.visit();
  const view = router.view();
  const owner = `${tenant.id}|${user.id}`;
  const given = useMemo(() => ({ view, owner }), [view, owner]);
  useScrollPlace(view);
  useFocusOnMove(visit);

  const body = !screen
    ? html`<${Notice} tone="wait" title="There is no such screen" action=${html`<${Button} onClick=${() => show('menu')}>Choose a screen<//>`}>The address may be old, or that part is not installed here.<//>`
    : !mayOpen(screen, user.roles ?? user.role)
      ? html`<${Notice} tone="wait" title=${`${screen.title} is not open to your role`} action=${html`<${Button} onClick=${() => show('menu')}>Choose a screen<//>`}>You are working as ${user.role}. Ask the owner if you need it.<//>`
      : html`<${ScreenHolder} key=${`${owner}|${visit}`} screen=${screen} given=${{ store: connection.store, ctx, run, navigate: router.navigate, params: at.params }} />`;

  return html`<div class="app">
    <a class="skip" href="#main" onClick=${(e) => { e.preventDefault(); document.getElementById('main').focus(); }}>Skip to the screen</a>
    <div class="top"><strong>${tenant.name}</strong>
      <${StatusButton} status=${status} short onClick=${() => show('status')} />
      <button type="button" onClick=${() => show('account')} aria-label=${`${user.name}, ${user.role}. Change person, business or theme`}><${Icon} name="user" size=${22} /><span class="two-lines">${user.role}</span></button>
    </div>
    <div class="rail">
      <div class="rail-name"><strong>${tenant.name}</strong>${tenant.place && html`<span>${tenant.place}</span>`}</div>
      <nav class="parts" aria-label="Parts"><ul>
        ${parts.map((p, i) => html`<li key=${p.id} class=${classes(p === part && 'is-here', spare && i >= ON_PHONE && 'is-spare')}>
          <a ...${menuLink(router, p.screens[0].route)} aria-current=${p === part ? 'true' : undefined}><${Icon} name=${p.icon} size=${22} />${p.title}</a>
          ${p === part && html`<ul class="screens">${p.screens.map((s) => html`<li key=${s.route}><a ...${menuLink(router, s.route)} aria-current=${s.route === route ? 'page' : undefined}>${s.title}</a></li>`)}</ul>`}
        </li>`)}
        ${spare && html`<li><button type="button" class=${classes('more', parts.indexOf(part) >= ON_PHONE && 'is-here')} onClick=${() => show('menu')}><${Icon} name="menu" size=${22} />More</button></li>`}
      </ul></nav>
      <div class="rail-foot">
        <${StatusButton} status=${status} onClick=${() => show('status')} />
        <button type="button" onClick=${() => show('account')}><${Icon} name="user" size=${22} /><span class="two-lines">${user.name}<small>${user.role}</small></span></button>
      </div>
    </div>
    <main class="main" id="main" tabindex="-1">
      ${part?.screens.length > 1 && html`<div class="chooser"><${Button} quiet icon="menu" onClick=${() => show('part')}>All ${part.title} screens<//></div>`}
      <div class="content">
        ${(connection.notes ?? []).map((note) => html`<${Notice} tone="bad" title=${note.title}>${note.body}<//>`)}
        ${wrongClock && html`<${Notice} tone="bad" title=${wrongClock.title}>${wrongClock.body}<//>`}
        <${Visit.Provider} value=${given}>${body}<//>
      </div>
      <${ToastList} reserve />
    </main>
    <${Menu} open=${showing === 'menu'} onClose=${hide} parts=${parts} route=${route} router=${router} />
    <${Menu} open=${showing === 'part'} onClose=${hide} parts=${part ? [part] : []} route=${route} router=${router} />
    <${StatusDialog} open=${showing === 'status'} onClose=${hide} status=${status} connection=${connection} />
    <${AccountDialog} open=${showing === 'account'} onClose=${hide} connection=${connection} />
    <${ConfirmHost} />
  </div>`;
}

export function SignIn({ connection, onSignedIn }) {
  const form = useForm({
    initial: { username: '', password: '' },
    after: 'keep',
    submit: async ({ username, password }) => { await connection.signIn(username.trim(), password); onSignedIn(); },
  });
  const wrong = form.failure && /sign in again/i.test(form.failure.title) ? { ...form, failure: { title: 'That name and password do not match', detail: '', todo: 'Check both and try again.' } } : form;
  return html`<main class="sign-in"><div>
    <h1>Sign in to work</h1>
    <${Form} form=${wrong} submitLabel="Sign in" big>
      <${TextInput} label="User name" autoComplete="username" autoFocus required ...${form.field('username')} />
      <${TextInput} label="Password" type="password" autoComplete="current-password" required ...${form.field('password')} />
    <//>
  </div></main>`;
}

export function BootProblem({ error }) {
  const said = errorText(error);
  return html`<main class="boot"><h1>The suite could not start</h1><${Notice} tone="bad" title=${said.title}>${said.detail}<//>
    <div><${Button} main onClick=${() => location.reload()}>Try again<//></div></main>`;
}
