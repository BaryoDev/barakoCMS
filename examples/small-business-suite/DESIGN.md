# Design

A web suite for small Philippine businesses on barakoCMS: hotel, point of sale, inventory, construction and books. One login, one
rule set, each business in its own tenant.

It is a solution package plus a web client. No module and no change to core: every rule that must hold inside the save is
configuration (D22), and it was checked on a running server first.

| Rule | Held by |
| :--- | :--- |
| One guest per room per night | a uniqueness rule on `roomNight` (Room, Night) while `Held` |
| Discount, tax and totals | computed fields with formulas, worked out by the server on every save |
| A ledger entry balances | a save rule on `journal`: sum of debits equals sum of credits |
| Ticket and folio numbers without gaps | numbering rules, `gapless` |
| All of a command or none of it | `POST /api/contents/batch` with an `Idempotency-Key` |
| Who may do what | roles, permission rules and named transitions |

## One rule set, two places it runs

The browser works without internet, so it needs the same arithmetic the server does. There is one copy of the rules: the formulas,
uniqueness rules, lifecycles, numbering and save rules in `package/`. The server runs them, and `web/engine/` runs the same text in the
browser. Nothing in the client carries a rate, a rounding step or a discount rule of its own. `tests/` replays the same commands
against both and compares every stored value.

## Append only

Every command is one batch of `create` and `transition` steps. Nothing is edited in place: a wrong charge is voided and posted
again, a room move releases nights and holds new ones. That gives an audit trail, makes a retry safe, and lets a day's reports be
worked out from the entries at any time.

## Layout

```
package/parts/*.json     shared, hotel, pos, inventory, construction, books: content types, roles, rules, numbering
package/dist/*.json      built packages: hotel, shop, construction, full (tools/build-package.mjs)
web/index.html           the client; plain ES modules, no build step
web/engine/              decimal, expression, rules, local store, API store, offline queue
web/parts/<part>/        commands.mjs (batches), reports.mjs (pure functions), screens/
web/shell/               navigation, sign in, dialogs, tables, printing, theme
web/demo/                made-up sample businesses, created through the same commands
tests/                   node --test
tools/                   package builder, server comparison, simulated year
```

## Interfaces

```js
// web/engine/decimal.mjs. Exact decimals that behave as System.Decimal does. Money is never a float.
dec(x)                       // from number, string, Dec
a.add(b) a.sub(b) a.mul(b) a.div(b) a.neg() a.cmp(b) a.eq(b) a.isZero()
a.round(places)              // half away from zero
a.toFixed(places) a.toNumber() a.toString()

// web/engine/expression.mjs. The language in docs/expressions.md.
compile(source) -> { evaluate(data, { now, timeZone }) -> value or null, reads: [field names] }

// Store: LocalStore, ApiStore and OfflineStore are the same to a caller.
await store.batch(steps, { key })   // steps as in docs/content-batch-write.md; throws StoreError { status, step, message }
await store.list(type, { where: { Field: value }, state, limit })   // [{ id, type, data, state, createdAt, createdBy }]
await store.get(id)
store.preview(type, data)           // the data with its computed fields filled in, nothing stored
store.definition(type)
store.can(action, type, transition)
store.on('change', fn)

// web/parts/<part>/commands.mjs
export async function checkIn(store, input, ctx) -> { steps, key, result }
// ctx = { now: Date, businessDate: 'YYYY-MM-DD', user: { id, name }, shift: id or null, settings, id(): new uuid }
// A command validates, builds steps and returns them. run(store, command, input, ctx) in web/engine/run.mjs submits the batch.
```

A list the client asks for is fetched page by page and capped; a report that hits its cap says so instead of showing a partial total.

## Money, tax and discounts

- Money fields hold plain numbers with two decimals (D17). Arithmetic is exact decimal, rounded half away from zero at the steps the
  formula names and nowhere else.
- Prices say whether they include VAT. Rates live in the `taxSetting` entry that a posted line copies, so an old bill never changes
  when a rate does.
- Every discount and tax rule waits for an accountant's confirmation. `docs/differences.md` lists what differs from the owner's
  earlier desktop programs, which rule is taken, and why.

## Not in this suite

It issues no official receipts or invoices, and it has no e-invoicing. Every printout says "Not an official receipt". Payroll, card
terminals and bank links are out.

## Working rules for this folder

- Plain characters only: nothing at or above U+2000 (no curly quotes, long dashes, ellipses, arrows or peso sign). Write `PHP`.
- Names, addresses and businesses in samples and tests are made up.
- Never name, quote or copy an earlier program. Rules only, in our own words.
- A test over a collection asserts its size first. A bug fix comes with a test that failed before it.
