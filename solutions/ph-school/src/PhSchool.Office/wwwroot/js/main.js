import { Refused, claimTab, onOfficeBusy, onSignInNeeded, signedInSchool } from './api.js';
import { $, button, done, fill, h, message, select } from './dom.js';
import { whoAmI } from './me.js';
import { forgetEverything, kept, useYear } from './records.js';
import { leave, signInOver, signInPage, watchIdle } from './signin.js';
import { count, today, yearName } from './words.js';
import { forgetAll, mayLeave } from './work.js';
import './paper.js';
import { attendance } from './screens/attendance.js';
import { balances } from './screens/balances.js';
import { cards } from './screens/cards.js';
import { charges } from './screens/charges.js';
import { classes } from './screens/classes.js';
import { enrolment } from './screens/enrolment.js';
import { forms } from './screens/forms.js';
import { learners } from './screens/learners.js';
import { isMissing, newSchoolPage, schoolName } from './screens/newschool.js';
import { payments } from './screens/payments.js';
import { setup } from './screens/setup.js';
import { account, staff } from './screens/staff.js';
import { vouchers } from './screens/vouchers.js';

const SCREENS = [learners, enrolment, payments, balances, charges, forms, vouchers, classes, cards, attendance, setup, staff, account];
// What a person does all day comes first, and is what opens after signing in.

function screensOf(me) {
  const first = me.isTeacher ? [classes, attendance, cards] : me.can('take_enrolment_step') ? [] : me.can('post_to_school_ledger') ? [payments, balances, charges] : [];
  return [...new Set([...first, ...SCREENS])].filter(s => s.shows(me));
}

const office = { me: null, years: [], year: null, screens: [], school: null, go, say, redraw, chooseYears, drawTools };
let here = { screen: null, with: {} };
let drawing = 0;

function say(text, bad) {
  $('last').textContent = text ?? '';
  $('last').classList.toggle('bad', Boolean(bad));
}

// The seconds are seen, and a screen reader hears the line once.
onOfficeBusy((seconds, late) => {
  const text = seconds ? `The office is busy, trying again in ${count(seconds, 'second')}.` : late ? 'The school server takes long to answer. Still waiting.' : '';
  if (!text || $('busy').hidden) $('busy-told').textContent = text;
  $('busy').hidden = !text;
  $('busy-seconds').textContent = text;
});

// The address only ever holds the name of the screen. What is open on it is kept in the tab's history.
function go(screen, more = {}, text) {
  if (!mayLeave()) return;
  forgetAll();
  here = { screen, with: more };
  history.pushState(here, '', `#${screen}`);
  draw(true, text);
}

async function draw(moved, text) {
  const mine = ++drawing;
  const screen = office.screens.find(s => s.id === here.screen) ?? office.screens[0];
  here.screen = screen.id;
  drawTabs();
  say(text ?? '');
  const place = $('view');
  place.classList.add('busy');
  let content;
  try {
    content = await screen.draw(office, here.with);
  } catch (problem) {
    if (!(problem instanceof Refused)) throw problem;
    content = [message('This could not be opened', problem.reasons.map(r => r.text), h('p.actions.space-above', null, button('Try again', () => { forgetEverything(); draw(); })))];
  }
  if (mine !== drawing) return;
  place.classList.remove('busy');
  fill(place, content);
  document.title = `${screen.label}, ${office.school}`;
  if (moved) { place.focus({ preventScroll: true }); scrollTo(0, 0); }
}

// Draws the screen again and says what was saved at the list it was saved in.
async function redraw(text, list) {
  await draw();
  const note = done(text);
  $(list)?.firstChild.after(h('div.space-below', null, note));
  note.focus();
}

function drawTabs() {
  fill($('tabs'), office.screens.filter(s => !s.hidden).map(s => h('a', {
    href: `#${s.id}`, 'aria-current': s.id === here.screen ? 'page' : null,
    onclick: e => { e.preventDefault(); if (s.id === here.screen) forgetEverything(); go(s.id); },
  }, s.label)));
  $('tabs').querySelector('[aria-current]')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
}

function drawTools() {
  $('school').textContent = office.school;
  $('who').textContent = `${office.me.displayName}, ${office.me.roleNames || 'no role yet'}`;
  fill($('tools'),
    office.years.length > 0 && h('label', { for: 'year' }, 'School year'),
    office.years.length > 0 && select(office.years.map(y => [y.id, yearName(y.StartYear)]), office.year.id, {
      id: 'year',
      onchange: e => {
        if (!mayLeave()) { e.target.value = office.year.id; return; }
        forgetAll();
        office.year = office.years.find(y => y.id === e.target.value);
        useYear(office.year.id);
        draw(false, `Now showing ${yearName(office.year.StartYear)}.`);
      },
    }),
    button('My account', () => go('account'), { id: 'my-account' }),
    button('Sign out', () => { if (mayLeave()) { forgetAll(); leave(); } }, { id: 'sign-out' }));
}

const currentYear = years => {
  const day = today();
  return years.find(y => y.StartsOn && y.EndsOn && y.StartsOn <= day && day <= y.EndsOn)
    ?? years.find(y => y.StartYear >= Number(day.slice(0, 4))) ?? years.at(-1) ?? null;
};

async function chooseYears() {
  office.years = office.me.reads('school-year') ? [...await kept('school-year')].sort((a, b) => a.StartYear - b.StartYear) : [];
  office.year = office.years.find(y => y.id === office.year?.id) ?? currentYear(office.years);
  useYear(office.year?.id);
  drawTools();
}

async function open() {
  await claimTab();
  if (!signedInSchool()) {
    $('folder').classList.add('quiet-folder');
    await signInPage();
  }
  let asking = null;
  onSignInNeeded(() => asking ??= signInPage('Sign in to go on.').finally(() => { asking = null; }));
  office.me = await whoAmI();
  const again = why => signInOver(office.me, signedInSchool() ?? office.me.tenant, why);
  onSignInNeeded(() => again('You were signed out.'));
  watchIdle(again);
  const name = await schoolName(office.me.tenant);
  office.school = name ?? office.me.tenant;
  if (isMissing(office.me, name)) { fill($('view'), newSchoolPage(office.me.tenant, name)); return; }
  office.screens = screensOf(office.me);
  $('folder').classList.remove('quiet-folder');
  await chooseYears();
  if (office.screens.every(s => s.hidden)) {
    fill($('view'), message('Nothing to show', ['Your account has no role in this school yet. Ask whoever adds people to the system.']));
    return;
  }
  here = history.state?.screen ? history.state : { screen: location.hash.slice(1), with: {} };
  if (!office.screens.some(s => s.id === here.screen)) here = { screen: office.screens[0].id, with: {} };
  history.replaceState(here, '', `#${here.screen}`);
  await draw(true);
}

// A mistake in the page itself. The details stay out of the console, since they could hold a name.
for (const kind of ['error', 'unhandledrejection']) {
  addEventListener(kind, e => {
    e.preventDefault();
    say('Something in this page went wrong. Nothing you typed is lost while it is open. Look whether the last thing was saved, and tell whoever looks after the system.', true);
    scrollTo(0, 0);
  });
}

addEventListener('popstate', e => {
  if (!office.me) return;
  if (!mayLeave()) { history.pushState(here, '', `#${here.screen}`); return; }
  forgetAll();
  here = e.state ?? { screen: location.hash.slice(1), with: {} };
  draw(true);
});

open().catch(problem => {
  if (!(problem instanceof Refused)) throw problem;
  fill($('view'), message('The school office could not be opened', problem.reasons.map(r => r.text), h('p.actions.space-above', null, button('Try again', () => location.reload()))));
});
