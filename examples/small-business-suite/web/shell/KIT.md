# The UI kit

Everything a screen needs comes from one import. `tests/browser/gallery.mjs` shows every piece at work. It is not in the product: `SHOTS=<folder> node tests/browser/shell.spec.mjs` opens it and keeps pictures of it.

```js
import { html, useState, Screen, DataTable, Button } from '../../../shell/kit.mjs';   // from web/parts/<part>/screens/x.mjs
```

`html` is htm bound to Preact. Components go in as `<${Button}>`, and `<//>` closes any component. Attributes are Preact's: `class`,
`onClick`, `onInput`. Hooks (`useState`, `useEffect`, `useMemo`, `useRef`, `useCallback`, `useContext`, `useId`) come from the same import.

This file is the contract. Names and props here do not change; new optional props may be added.

## Register a part

`web/parts/<part>/index.mjs`:

```js
import { registerPart } from '../../shell/registry.mjs';
import { Calendar } from './screens/calendar.mjs';

registerPart({
  id: 'hotel', title: 'Hotel', icon: 'hotel',
  screens: [
    { id: 'calendar', title: 'Room calendar', roles: ['Front desk', 'Supervisor'], component: Calendar, order: 10 },
    { id: 'folio', title: 'Guest bill', roles: ['Front desk'], component: Folio, order: 90, hidden: true },
  ],
});
```

- The route is `<part>-<screen>`: `#hotel-calendar`. An id already written as `hotel-calendar` is used as it is. Letters, digits, single hyphens.
- `roles` left out means everybody signed in. `Owner` sees everything. Names are those in `package/parts/shared.json`; case, spaces and hyphens do not matter.
- `hidden: true` keeps a screen out of the menu but reachable with `navigate`: use it for one record opened from a list.
- Registering the same part id again adds screens to it. That is how a part puts its reports under Reports:
  `registerPart({ id: 'reports', screens: [{ id: 'hotel-day', title: 'Hotel day', ... }] })` gives `#reports-hotel-day`. `setup` works the same way.
  Add `for: 'hotel'` beside `id` (or on one screen; a list is fine) so that a business without the hotel does not see it. Leave it out for what every business needs.
- Known part ids have a title, icon and place in the menu already: `hotel`, `pos` (Till), `inventory` (Stock), `construction` (Projects), `books`, `reports`, `setup`.
- `web/parts/index.mjs` lists the parts to load. A part that fails to load does not stop the others; Setup says which one and why.

## What a screen is given

```js
export function Calendar({ store, ctx, run, navigate, params }) { ... }
```

| Prop | What it is |
| :--- | :--- |
| `store` | as in DESIGN.md |
| `ctx` | as in DESIGN.md, always current: `now`, `businessDate`, `user { id, name, role }`, `shift`, `settings`, `id()`. Also `tenant { id, name, address }` and `ctx.update({ shift, businessDate })`, which every screen then sees. `settings` is the data of the `business` entry |
| `run` | `await run(command, input, options)`. Submits the command and returns what the engine returns. Throws `StoreError` |
| `navigate` | `navigate('hotel-folio', { id })`. `id` is kept in the address (`#hotel-folio--<id>`) and survives a reload; other values are kept for the Back button and a reload. `navigate(route, values, { once: true })` gives them to this opening only: always use it for what fills in a form. A menu link gives nothing but the address |
| `params` | what `navigate` passed, `{}` when nothing was |

Say what was saved, every time:

```js
await run(checkIn, values, {
  saved: (r) => ({ title: `Checked in, booking ${r.result.number}`, detail: 'Room 204 until 26 Dec.', undo: () => run(cancelCheckIn, { id: r.result.id }) }),
});
```

`saved` returns a string or `{ title, detail, undo, undoLabel, open, openLabel }`. The message stays until it is closed. Use `saved` rather than calling
`toast.good` after `run`: without internet it adds that the entry is kept on this device and sent later.

Lists:

```js
const guests = useList(store, 'guest', { where: { State: 'In' } });   // { rows, loading, error, reload }; reloads when the store changes
const { value, loading, error, reload } = useLoad(() => dayReport(store, day), [store, day]);
```

`<${Loading} of=${guests}>${() => html`<${DataTable} .../>`}<//>` shows a waiting line, the error with a Try again button, or the content.

What a person looks at, such as a filter, a search or a tab, goes in `useKept` and not in `useState`:

```js
const [tab, setTab] = useKept('tab', 'open');
```

It is there again after Back and after going from an entry back to its list, with the place on the page. A menu link opens the screen without it, and so does `navigate(route, values, { fresh: true })`: use that after a save, when the filter could hide what was just made. `DataTable`
keeps its sort order and page the same way, by its `caption`, so give each table on a screen its own. Never use `useKept` for what gets saved: a form has its draft.
The days of a report come from `useReportRange(ctx)` or `useReportDay(ctx)` in `parts/shared/report-days.mjs`: `[value, set, note]`. The next report starts with
the days chosen last, so put `note` under the boxes: it says so and leads back to the usual days.

## Screen, Button and layout

```js
html`<${Screen} title="Arrivals" sub="Thu 24 Dec 2026"
  main=${html`<${Button} main icon="plus" hotkey="F2" onClick=${add}>New booking<//>`}
  more=${html`<${CsvExport} name="arrivals" columns=${columns} rows=${rows} />`}>
  ...
<//>`
```

- `Button`: `main` (the one amber action; one per screen), `danger` (only for removing or voiding), `quiet` (text only), `big`, `icon`, `busy`, `disabled`,
  `hotkey` (`'F2'`, `'Ctrl+Enter'`; shown on the button and active while the button is on screen; behind an open dialog it is off).
- `useHotkeys({ F4: fn })` for a key with no button.
- `OtherDevices { store }` goes above the form that closes a shift: what another device still holds is not in the figures.
- `Panel { title, action }`, `Stack` (vertical gap), `Row` (wraps on a phone), `Columns { min: 280 }`, `Notice { tone, title }`, `Empty { title, body, action }`, `Icon { name, label }`.
- Tones everywhere: `neutral`, `good`, `wait`, `info`, `bad`. `bad` is red: only for something wrong.

## Fields

Every field takes `label`, `value`, `onValue(next)`, `hint`, `error`, `required`, `disabled`, `name`, `hideLabel` (still read aloud), `autoFocus`.

| Component | Value | Extra props |
| :--- | :--- | :--- |
| `TextInput` | string | `multiline`, `type` (`tel`, `email`, `password`), `placeholder`, `autoComplete`, `inputRef`, `onEnter` |
| `MoneyInput` | decimal string `'1250.50'`, or `''` | `min`, `max`, `allowNegative`, `big`, `currency` (default `PHP`) |
| `QuantityInput` | decimal string `'2.5'`, or `''` | `places` (default 3), `unit`, `min`, `max`, `step`, `buttons` (plus and minus) |
| `DateInput` | `'2026-12-24'` or `''` | `min`, `max`, `buttons` (day before, today, day after) |
| `DateRange` | `{ from, to }` | `nights` (to is the day they leave; shows the count), `presets` (default true unless `nights`) |
| `Select` | string | `options: [{ value, label }]` or strings, `placeholder` |
| `Choice` | string | `options`: up to five big buttons to pick one from |
| `Checkbox` | boolean | |
| `SearchPicker` | the picked id or `''` | `options: [{ id, title, sub, aside, search }]` or `find: async text => options`; `picked` (the option for `value` when using `find`); `onPick(option)`; `create: { label, onCreate(text) }`; `clearOnPick` for a till that scans one after another |

A money or quantity value that cannot be read stays in the box as typed, comes back from `onValue` as typed, and is refused by the form.
Pass values to commands as they are: `dec('1250.50')` reads them. Never `parseFloat`.

## Form

```js
const form = useForm({
  draft: 'hotel-booking',                       // keeps unsaved typing on this device, per business and user. Leave out for none
  initial: { guest: '', from: ctx.businessDate, rate: '' },
  check: (v) => ({ guest: !v.guest && 'Choose a guest.', rate: checkMoney(v.rate, { required: true, min: 0 }) }),
  submit: (v) => run(book, v, { saved: (r) => `Booking ${r.result.number} saved` }),
  after: 'clear',                               // or 'keep'. After a save: back to initial, or leave the values
});
html`<${Form} form=${form} submitLabel="Save booking" hotkey="F9" onCancel=${back}>
  <${TextInput} label="Guest" ...${form.field('guest')} />
  <${MoneyInput} label="Rate a night" ...${form.field('rate')} />
<//>`
```

`check` returns an object of messages; empty or false means fine. On a refusal the first bad field gets the focus. A `StoreError` is explained in the form and
nothing typed is lost. A `CommandError` whose `field` is a field of the form is shown beside that field. Also there: `form.values`, `form.set({ rate: '900' })`, `form.reset(values)`, `form.busy`, `form.dirty`, `form.submit()`.
`checkMoney(text, { required, min, max, allowNegative })` and `checkQuantity(text, { required, min, max, places })` give a message or `''`.

Outside a form:

```js
const act = useAction();                         // act.busy; act.go never throws, an error is shown until closed
html`<${Button} busy=${act.busy} onClick=${() => act.go(() => run(release, { id }))}>Release<//>`
```

## Asking and telling

```js
html`<${Dialog} open=${open} title="Move room" onClose=${close} footer=${html`<${Button} main onClick=${move}>Move<//>`}>...<//>`
const ask = useConfirm();
const yes = await ask({ title: 'Void charge 000123?', body: 'It stays in the record, crossed out.', confirmLabel: 'Void charge', danger: true, reason: 'Why?' });
if (yes) await run(voidCharge, { id, reason: yes.reason });   // false when they said no
const toast = useToast();  toast.good('Copied'); toast.info(...); toast.bad(error or string);
```

`ConfirmDialog { open, title, body, confirmLabel, danger, reason, onConfirm({ reason }), onClose }` is the same thing as a component.
A dialog keeps the focus, closes on Escape, gives the focus back, and does not close on a click outside. Never use `window.alert`, `confirm`, `prompt`, `print` or `open`.

## Showing things

```js
html`<${DataTable} caption="Guest bills"
  columns=${[
    { key: 'Number', title: 'Bill' },
    { key: 'Guest', title: 'Guest' },
    { key: 'Total', title: 'Total', type: 'money', total: true },
    { key: 'State', title: 'Status', render: (row) => html`<${StatusTag} tone="wait">Open<//>` },
  ]}
  rows=${rows} rowKey=${(r) => r.id} onOpen=${(r) => navigate('hotel-folio', { id: r.id })} sort="-Number"
  empty=${{ title: 'No bills yet', body: 'A bill starts when a guest checks in.' }} />`
```

- Columns: `key` (dots allowed: `data.Total`), `title`, `type` (`text`, `money`, `qty`, `number`, `date`, `datetime`), `value(row)` for sorting, totals and export, `render(row)` for show, `total` (true, or a value worked out by your report), `sort: false`, `wrap`.
- `phone`: `'cards'` (each row becomes a card; the default above three columns) or `'scroll'` (sticky first column; better for ledgers).
- Totals add up all rows with exact decimals, not only the page shown. Above 300 rows it shows a page at a time.
- `capped=${true}` when the list was cut off at a limit: it says so and shows no totals.

`StatusTag { tone }`, `KeyFigure { label, value, type, note, tone, onClick }` inside `KeyFigures`, `Tabs { tabs: [{ id, title, count }], value, onValue, label }` with the panel as children,
`Stepper { steps: ['Guest', 'Room', 'Confirm'], current: 1, onStep }` (steps already done can be gone back to), `Facts { items: [[label, value]] }`.

### TimelineGrid

```js
html`<${TimelineGrid} label="Room calendar" start="2026-12-20" days=${14} today=${ctx.businessDate}
  rows=${[{ id: 'r1', label: '101', sub: 'Twin', tone: 'wait', note: 'To clean' }]}
  bars=${[{ id: 'b1', rowId: 'r1', from: '2026-12-22', to: '2026-12-25', label: 'M. Reyes', tone: 'good', sub: 'Paid' }]}
  onOpen=${(bar) => ...} onPick=${({ rowId, from, to }) => ...} />`
```

Picking over a day that is taken never calls `onPick`. The grid says which day is taken and by whom; to answer in your own way pass `onTaken=${({ rowId, from, to, date, bar }) => ...}`, where `date` is the first taken day.

`to` is the day they leave, so a bar runs from midday to midday and two guests can share a day. With `whole` a bar covers whole days and `to` is the last day (projects).
Arrow keys move, Shift with an arrow picks more days, Enter opens a bar or picks the days, Home and End go to the ends of the row. With a mouse, drag over free days.
There is no dragging of bars: offer Move in the dialog you open. `DayNav { start, days, onStart }` is the row of buttons that moves the window.

### PrintSheet and CsvExport

```js
html`<${PrintSheet} open=${printing} onClose=${close} name="sale-slip" size="80mm" title="Sale 000123" business=${ctx.tenant}>
  <${SheetRows} rows=${[['2 x Coffee', '180.00'], ['Total', '180.00', 'strong']]} />
<//>`
```

`name` ends up in the page as `data-print="sale-slip"`, so a check can find the paper. `size` is `'80mm'` or `'A4'`. The preview shrinks to the width of the screen and can be shown larger. It is a preview with a Print button. "Not an official receipt" is printed on every sheet and no prop removes it. A column with `nowrap: true` never breaks inside a cell, and a date never does. `SheetTable { columns, rows, totals }` prints
a table with the same columns as `DataTable`. `CsvExport { name, columns, rows }` is a button; where saving a file is not allowed it offers the text to copy.

## Values

`money(x)` gives `1,250.50`; `money(x, { currency: true })` gives `PHP 1,250.50`; `qty(x)`, `sum(list)` (a Dec), `showDate('2026-12-24')` gives `Thu 24 Dec 2026`, `showDate(d, 'short')` gives `24 Dec`,
`showTime(iso)` gives `24 Dec, 2:05 PM` in Manila, `today()`, `addDays(day, n)`, `daysBetween(a, b)`, `eachDay(from, to)`. Days are plain `YYYY-MM-DD` text in Asia/Manila.

`errorText(error)` gives `{ title, detail, todo, retry }` in plain words for anything thrown.

## Practice businesses and the real server

`web/config.json` with `"baseUrl": null` gives the practice copy; an address there gives the real server. `web/demo/index.mjs`, when it exists, gives the sample businesses:

```js
export const businesses = [{ id: 'inn', name: 'Sample Seaside Inn', place: 'Sample Town', parts: ['hotel', 'books'], async seed(store, { users, newId, today }) { ... } }];
export const users = [{ id, name, role: 'Front desk', roles: ['Front desk'] }];   // optional: one person for each role is made up without it
```

`seed` runs once, on an empty store in memory that is then kept, signed in as the first user. `parts` are the parts that business uses (all when left out; Reports and Setup are always there). The package reaches the browser as
`web/package/suite.mjs`: run `node tools/copy-package-to-web.mjs` after `tools/build-package.mjs`.

Take every id from `ctx.id()` and the time from `ctx.now` inside a command. When an answer is lost, `run` repeats the command with the same ids and time, which is what keeps it from being saved twice.

## House style

- One `main` button on a screen. Say what it does: "Take payment", not "Submit".
- Say what happened, with the number, and how to undo it. Never only "Success".
- Plain words, sentence case, no exclamation marks. Plain ASCII only in source: no curly quotes, long dashes or peso sign.
- Nothing moves, refreshes or disappears by itself. No timers a person has to beat.
- Use the CSS variables in `theme.css` (`--ink`, `--muted`, `--line`, `--sea`, `--act`, `--gap`). No hex colours in a part.
