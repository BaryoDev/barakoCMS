# Connectors

A connector is a third party this instance can call: a base URL, how to authenticate, and the
credentials. Request definitions and collection syncs name a connector by its slug, so the
credential is entered once and nothing that composes a request ever holds it.

## Managing them

`GET /api/connectors` lists and `GET /api/connectors/{slug}` reads one, both behind
`view_connectors`. `POST /api/connectors` creates, `PUT /api/connectors/{slug}` edits,
`DELETE /api/connectors/{slug}` deletes (see [Deleting a connector](#deleting-a-connector)) and
`POST /api/connectors/{slug}/test` sends one probe to `probePath` with the credentials attached,
all four behind `manage_connectors`, as are restore and erase. `GET /api/connectors?deleted=true`
needs both capabilities. Admin and
SuperAdmin hold both by default. Every write and every test is in the audit log, with the names of
the secrets held and never a value.

## Authentication

`auth` is one of:

| `auth` | `settings` | `secrets` | What is sent |
| --- | --- | --- | --- |
| `None` | | | Nothing. |
| `Basic` | `Username` | `Password` | `Authorization: Basic`. |
| `BearerToken` | | `Token` | `Authorization: Bearer` with the stored token. |
| `ApiKeyHeader` | `HeaderName` | `ApiKey` | The key in the named header. |
| `OAuth2ClientCredentials` | `TokenUrl`, `ClientId`, optional `Scope`, `Audience`, `ClientAuth` | `ClientSecret` | `Authorization: Bearer` with a token fetched from `TokenUrl`. |

Setting and secret names are case sensitive. A connector missing a setting or a secret its `auth`
needs is saved as it is, and a send or a test says which one is missing.

`settings` are stored and returned as plain text, so a setting whose name reads as a credential
(it holds a word such as `token`, `password`, `secret`, `apikey` or `authorization`) is refused
with a 400 that points at `secrets`. The settings in the table above are accepted, `TokenUrl`
included.

## Secrets

`secrets` is write only. Each value is encrypted under `Connectors:Key` (see
[SECURITY.md](../SECURITY.md)) and stored in its own document, and no endpoint returns one: a
response carries `secretKeys`, the names of the secrets that are set.

On an update, a secret that is left out is kept and one sent as an empty string is removed. Two
edits do not keep a secret that is left out, because whoever makes the edit cannot read the stored
value and it would go somewhere nobody entered it for:

- `baseUrl` moving to another scheme, host or port needs every stored secret entered again or
  cleared in the same request.
- `settings.TokenUrl` being new, or changing at all, needs `ClientSecret` entered again or cleared
  in the same request. The whole URL is compared, path included, since a token endpoint is one
  exact address.

Credentials go only over `https`. A connector with an `auth` other than `None` sends them over
plain `http` only to a host and port listed in `Webhooks:AllowedHosts` (see
[webhooks.md](webhooks.md)). Loopback is not exempt, since the address guard refuses an unlisted
loopback address anyway. Anywhere else the probe, a send, a fetch and the token request are
refused before a secret is read, and the result says to use an `https` URL. The same applies to
`settings.TokenUrl`, because the token request carries `ClientSecret`. A connector with `auth` set
to `None` can still use `http`. Listing a host also lets that name resolve to a loopback, private
or carrier-grade address, for webhooks and connectors alike, so list a receiver you run, not a
public host you only need plain `http` for.

Testing a connector writes only its last test time and result, so a test that is still out when an
update lands does not undo the update.

## Inbound section

A connector can describe how its party signs what it sends to this host, so one connector covers
both directions. The section is optional, and a connector stored without one works as before.

```json
{
  "inbound": {
    "scheme": "Svix",
    "allowedEvents": ["email.bounced", "email.complained"],
    "secret": "the-inbound-signing-secret"
  }
}
```

- `scheme` is `Hmac` or `Svix`, the schemes `IInboundWebhookVerifier` checks. A `Svix` secret is the
  base64 key, optionally prefixed `whsec_`, and is refused on save when it is not base64. Left out on
  create it means `Hmac`; left out on an update it keeps the stored scheme.
- `allowedEvents` lists the provider event names the connector may send. Empty means any. At most
  100 names. Left out on an update it keeps the stored list; send `[]` to clear it.
- `secret` is write only, like `secrets`. It is encrypted under `Connectors:Key` and stored as the
  secret `InboundSecret`, and no endpoint returns it. The read has `inbound.secretSet` and lists
  `InboundSecret` in `secretKeys`. On an update, an absent `secret` keeps the stored one and an empty
  string removes it. `InboundSecret` is set only here: the plain `secrets` map refuses that key. An
  update with no `inbound` leaves the section alone. Moving `baseUrl` does not
  ask for `InboundSecret` again, because it is never sent to that address.

From 6.0 an `Hmac` request with no timestamp header, so a signature over the body alone, is refused
with `BadSignature` unless the receiver sets `AllowBodyOnlySignature` to `true` on the
`InboundWebhookRequest` it builds. The section has no setting for it. A receiver names a
`TimestampHeader` instead, and the sender signs `{timestamp}.{body}` inside the five minute window.
`Svix` is unchanged.

The configuration export (`connectors` section) carries `inbound.scheme` and `inbound.allowedEvents`,
and `InboundSecret` by name only, the same as every other held secret. A document that puts a
`secret` in `inbound`, or lists `InboundSecret` in `secrets` with no `inbound` section, is refused.

A deleted connector keeps its `InboundSecret` with its other secrets until it is erased (see
[Deleting a connector](#deleting-a-connector)).

## Deleting a connector

`DELETE /api/connectors/{slug}` marks the connector deleted and answers 204 as it always did. The
connector and its encrypted secrets stay where they are through a restore window. Nothing reads or
uses them while it is deleted:

- It is gone from `GET /api/connectors` and `GET /api/connectors/{slug}`, and `PUT` and
  `POST .../test` answer 404.
- A request definition, a Request or Webhook workflow step, a collection sync and a saved request
  that name it report the connector as missing. The sender also refuses a connector object marked
  deleted. That check reads the object it is handed, so a send that already holds a connector
  loaded before the delete completes, and the next one does not.
- The configuration export and a plan or apply do not see it. A document that leaves a live
  connector out deletes it the same way, and keeps its secrets. A document that names a deleted
  connector's slug erases that connector and its secrets and creates a new one, and the plan says
  so in a note.
- The startup re-wrap of secrets under a new key still moves its secrets to the current key.
  Re-encrypting is not using them, and it means a key retired while a connector is deleted does
  not leave them unopenable after the restore.
- A deleted connector's field grants do not count when a content type field is renamed or removed.
  Restore checks the grant again, so one that names a missing or hidden field is refused there.

The routes, all behind `manage_connectors`:

- `GET /api/connectors?deleted=true` lists them, with `deletedAt`. It is a filter on the list, as
  for saved queries, so a connector slugged `deleted` is still read by `GET /api/connectors/deleted`.
  It is a list read, so it needs `view_connectors` and, for the deleted ones, `manage_connectors`
  too. A caller with only `view_connectors` gets 403.
- `POST /api/connectors/{slug}/restore` brings one back with the secrets it kept, as they were
  when it was deleted. Its `allowedFields` are checked again as an update checks an added entry,
  by the caller restoring it: a field they may not read answers 403, and one removed, renamed or
  Hidden meanwhile answers 400, and the connector stays deleted. A secret rotated before the
  delete comes back rotated, and one cleared before it stays cleared. Restore answers 404 for a live connector.
- `DELETE /api/connectors/{slug}/erase` removes a deleted connector and its secrets for good. A
  live connector cannot be erased in one call (404).

A deleted connector still holds its slug. Creating a connector with that slug erases the deleted
one and its secrets in the same save, as creating a role with a deleted role's name does, so a
create after a delete answers as it always did and the new connector, which has a new id,
inherits nothing. The erase is
audited as `connector.erased` with the reason `slug reused`. A live slug is still a 409.

Create, update, delete, restore, erase and a configuration apply of one slug take a lock on that
tenant and slug and run one after another, so a `PUT` that arrives after a delete answers 404.
A save that names `allowedFields` takes the field change lock of each type it names first, lowest
name first, and the slug lock after, the order a configuration apply holds them in, so the two
cannot wait on each other. A configuration apply takes every slug's lock before it reads any
connector. One planned as an update that finds the connector deleted since answers with an error
telling the caller to plan again, and does not erase it. A test that finds the connector erased
while the probe was out answers 404 and records nothing.

The audit log records `connector.deleted`, `connector.restored` and `connector.erased`. A connector
deleted longer than `Retention:DeletedObjectDays` (30 days by default) is erased by a timed sweep, with
its secrets, under the slug's lock and with a `connector.erased` row whose reason is `retention window`
and whose actor is `retention`. A connector restored first is live and is not touched. `0` or less
turns the sweep off. See [configuration.md](configuration.md#deleted-objects). Erasing a tenant is not
built yet. When it is, it must erase its deleted connectors and their secrets with the live ones.

**Rolling back.** A release before this one does not know the deleted marker, so it lists, reads
and sends through a deleted connector as if it were live. Erase what should stay gone before
rolling back. No index is added, so there is no migration.

## Webhook action

A `Webhook` action can name a connector in place of `Url` and `Secret`:

```json
{ "type": "Webhook", "parameters": { "Connector": "company-hooks" } }
```

The connector's `baseUrl` is the target. If the connector holds a secret named `SigningSecret`, it
signs the delivery as `Secret` does (see [webhooks.md](webhooks.md)); with none, the delivery is
unsigned. A signed delivery to an `http` base URL is refused unless `Webhooks:AllowInsecureSignedUrls`
is on. The address guard and the delivery log are the ones a plain `Webhook` has.

- A workflow that sets `Connector` together with `Url` or `Secret` is refused on save.
- The connector is looked up in the run's tenant. A missing, disabled or other tenant's connector
  fails the action with a message naming the slug, and nothing is sent.
- A workflow with `Url` and `Secret` and no `Connector` runs as before.

## OAuth 2.0 client credentials

```json
{
  "name": "Records",
  "slug": "records",
  "baseUrl": "https://api.provider.example",
  "auth": "OAuth2ClientCredentials",
  "settings": {
    "TokenUrl": "https://identity.provider.example/connect/token",
    "ClientId": "the-client-id",
    "Scope": "invoices.read invoices.write"
  },
  "secrets": { "ClientSecret": "the-client-secret" }
}
```

Before a call, the sender posts `grant_type=client_credentials` to `TokenUrl`, with `scope` and
`audience` when those settings are present, and attaches the `access_token` it gets back as a
Bearer header. The client id and secret go in an HTTP Basic header by default, each form encoded
first as RFC 6749 section 2.3.1 says. A provider that wants them in the form body instead gets
`"ClientAuth": "Body"`.

The token request uses the same outbound client as the call itself, so `TokenUrl` meets the same
address guard (no loopback, link-local or private address) and redirects are not followed. That
client's timeouts end when the response headers arrive, so the token request has a deadline of its
own: 30 seconds from the first byte sent to the last byte of the answer read, after which it is
reported as timed out. At most 64 KB of the answer is read.

**Caching.** A token is kept in memory, per API instance, under the tenant, the connector and the
connector's `updatedAt`. It is reused until 30 seconds before `expires_in` runs out, and for an
hour at most. An answer with no usable `expires_in` is kept for one minute. Editing a connector
gives it a new `updatedAt`, so the next call asks for a new token. One tenant holds at most 32
tokens; past that, that tenant's token closest to expiry is dropped, so a tenant with many
connectors does not push another tenant's tokens out. The instance holds at most 256 across all
tenants, and past that the one closest to expiry is dropped whoever it belongs to. A token is never
written to the database, a log, a workflow run or a response.

**A 401 from the provider.** When the provider answers 401 to a cached token that is at least a
minute old, the sender drops it, asks for one new token and sends once more. If that is refused
too, the 401 is the result. A 401 to a token fetched for that same call, or to one granted less
than a minute ago, is not repeated, so a provider that answers 401 for a reason a token cannot fix
costs at most one extra token request a minute.

**When the token endpoint does not grant a token.** Nothing is sent to the provider, and the
failure is reported the same way a failed call is: a sentence in the workflow run or the test
result. The sentence names the token endpoint's host and the status code. It names the OAuth
`error` code only when it is one of the standard ones (`invalid_client`, `invalid_scope` and so
on), and never quotes the body, since an error body can repeat what was sent. A collection sync
records only that the credentials could not be attached and says to test the connector, as it does
for every other `auth`. A failed grant is not remembered: the next call asks the token endpoint
again.

**Limits.** This is the client credentials grant only. A provider that wants a signed JWT assertion,
a refresh token or a user's consent is not covered. Each API instance holds its own token, so N
instances make N token requests per lifetime. Two calls arriving together with no token cached each
ask for one.

## Keeping values from the response

A request definition can keep named values from the provider's answer as step outputs, so a later
step can use them, for example saving a model's reply as a draft entry with `CreateEntry`.

```json
{
  "outputs": { "plan": "$.choices[0].message.content" },
  "missingOutput": "Fail",
  "maxOutputLength": 2000
}
```

The workflow lists the names it wants kept in the step's `capture`, and a later step reads one as
`{{actions.N.plan}}`. A name the workflow does not capture is dropped before the run is stored.

- A path is property names and array positions only (`$.a.b[0].c`). No wildcard, recursive descent,
  slice or filter. At most 20 outputs per request.
- Only the named paths are read. Headers are never read and the body is never stored whole. The body
  is read up to 256 KiB.
- `missingOutput` is `Fail` by default: a path that finds nothing (or null) fails the step and names
  the output. `Empty` keeps an empty string instead. A response that is not JSON fails under both.
- A value longer than `maxOutputLength` (1 to 2000, default 2000) fails the step with the cap named.
  It is never cut.
- A 200 whose body is not JSON fails the step permanently, since the same call would answer the same
  way. So does a body over the read cap, which is refused from its declared length or cut off while
  streaming, before the rest is read.
- A value that repeats a credential the request sent fails the step and is not quoted. It compares
  decoded strings, including every string inside an object or array output, and catches exact copies
  only: a credential the provider changed in case or encoding is not caught. A credential shorter
  than 6 characters is not looked for, since it would match almost any value.
- Saving a request without `outputs`, `missingOutput` or `maxOutputLength` keeps the stored ones. An
  empty `outputs` object clears them.
- These failures are not retried: the same call would answer the same way.
- A value that holds `{{createdBy.email}}` or `{{actions.0.token}}` is kept and passed on as that
  text. It is never run as a template.

## Granting fields

A Request composes only Public fields by default. `allowedFields` lets one connector send named
fields that are Sensitive or Members, and no other connector gets them. Each entry is `Type.Field`,
a top level field of a content type, compared ignoring case: `Invoice.AccountNumber`. At most 200
entries. A grant is not a way round the Hidden level: a Hidden field cannot be granted, and neither
can a field its owner can hide per entry (`shownWhenListedIn`). An entry whose own sensitivity is
Hidden is never sent through a grant.

- **Who may grant.** Saving `allowedFields` needs `manage_connectors`, and read rights on each
  field the save adds, so nobody grants a field they could not read. Taking an entry out needs no
  read right. `allowedFields` left out keeps the stored list, an empty list clears it, and an entry
  already on the connector stays when it is sent again, without a read check. The apply of a
  configuration file or a seed skips the read check only. Everything else above applies to it.
- **Who sees it.** Only a `manage_connectors` holder sees `allowedFields`, in the list, a read, the
  configuration export and every response. An export without it, applied back, keeps the stored
  grant, and its plan does not call that a destructive change. A plan for any other caller never
  reads the stored list, counts it toward the change status or checks an entry. A document that
  sends `allowedFields` gets one fixed note that grants are planned only for callers who may
  manage connectors.
- **While a field change runs.** A save that adds an entry takes the content type's field change
  lock, the one the block bindings take. It answers 409 while a field change is running on a type
  an added entry names. This covers create, update and a configuration apply, not a plan.
- **Moving `baseUrl` clears the grant.** A change of scheme, host or port, of the path (compared
  as written, a trailing slash ignored) or of the query counts. A list sent in the same request as
  the move is judged as all new entries. The move and the clear happen together or not at all. A
  seed that skips the move as destructive keeps the grant too.
- **Run time.** Every attempt reads each field's level again. A field that was revoked, raised to
  Hidden, renamed, or whose type was deleted is refused on the next run, with the field named and
  never its value. A grant naming a type or a field that no longer exists fails closed.
- **Where a granted field may go.** In the path, headers and body of a Request, in the `Job` of a
  [`Wait` that polls](workflow-runs.md#polling-a-stored-request), in a collection
  sync, and in the rows of a `{{query.*}}` hole: a query's projection, filter and sort may name a
  granted field, and a followed `Reference.Field` needs a grant on the referenced type. A
  top level field is judged by its first segment, so `{{data.Product.Name}}` is judged as
  `Product`. Expressions, loops and `row.*` holes are still refused in a Request, granted or not.
  Email and SMS steps, webhooks and Publish are not changed by a grant.
- **Dry run.** `POST /api/requests/{slug}/dry-run/{entryId}` masks a granted value with `***` in
  the URL, the headers and the body when the caller may not read that field, one hole at a time.
  Whether a query hole is masked is decided from the caller and the schema before any row is read:
  it is masked when the query reads a granted field the caller does not read on every entry (a field
  with a per-entry rule counts as not read), or follows a reference. A masked preview shows one row
  with a key for each field the query projects and `***` for every value, does not run the query,
  skips the "matched no rows" refusal, and adds a `note` saying the rows and whether the query
  matches are not shown. The same request previews identically whether it would match nothing or
  many entries. A caller who reads every field sees the real rows and the real refusal.
- **Saving a workflow.** A saver who cannot read a granted field that one of the workflow's Request
  templates names, that a polling `Wait` names in `Job`, or that a `{{query.*}}` row projects, filters, sorts on or follows, is refused,
  and the field is named. A Request whose path is itself templated (`{{` in the slug) names no
  connector until it runs, so each request in the tenant whose connector has grants is checked as
  if the step named it, with the same checks. With no granted connector nothing changes. The read check runs when a workflow is
  saved, so a later request edit or a later grant is the connector admin's call.
- **Changing the type.** Removing or renaming a field, or deleting a content type, answers 409
  naming the connector while a grant names it (see [field-changes.md](field-changes.md)).
- **Audit.** The connector's create, update, delete, restore and erase rows hold the old and new lists as field
  names, never values. The actor is the user for the API, and `config:<file name>` for a file or
  seed apply.

## The delivery log

Every send a workflow's `Request` action makes through a connector leaves one row, the way a
webhook delivery does. `GET /api/connector-deliveries` lists them newest first, paginated, behind
`view_workflow_runs`, the capability the webhook delivery list uses. A
[`Wait` that polls](workflow-runs.md#polling-a-stored-request) leaves a row, with no response body,
only for a poll that did not go through. A 200 that reports a failed job, or a state that is in
neither list when `Pending` is set, went through, so it leaves none. A poll cut off at its 10 second
limit leaves none either.

A host that logs `System.Net.Http` at Information also writes each request's path to its own log, a
poll's job included when the path holds it. The shipped settings log `System` at Warning.

The list takes these filters:

- `connector`: a connector's slug.
- `requestSlug`: a request definition's slug.
- `workflowId` and `runId`.
- `status`: `2xx`, `3xx`, `4xx`, `5xx`, or `failed` for a row with no response. An unknown value
  is a 400.

**One row is one attempt at the action**, not one HTTP request. A send that met a 401, was granted
a new token and went once more is one row whose `requestsSent` is 2, holding the last answer. A
request refused before anything went out (the composer refused it, or the credentials could not be
attached) is a row with `requestsSent` 0 and the reason in `error`. The token request has no row.
`requestsSent` counts what the sender sent, not the outbound client's own retries of a failed
connection.

Each row holds the workflow id, the run id, the trigger event and the attempt number when the
runner made the call, the connector's id and slug, the request's slug, the method, the URL cut to
scheme, host and port, the request headers, the response status, the response body, the duration
and `error`, which also says when a response arrived and the request's success rule was not met.

**What a row never holds.** The request body is not stored, and the URL is cut to scheme, host
and port. A request header keeps its name and has `[redacted]` for a value unless its value is what
the request definition composed, its name does not read as a credential, and it quotes none of the
values that were redacted. So the header the connector's credential went out in is redacted
whatever it is called. A name reads as a credential when the workflow parameter classifier says so
(with or without its `-` and `_`), when it contains `auth`, `cookie` or `signature`, or when `key`
stands in it as a whole word, as in `X-Functions-Key` or `Ocp-Apim-Subscription-Key`. An
idempotency key is not one.

The response body is the first 4096 bytes, with these taken out of it wherever they appear:

- every redacted header value, the token without its scheme, and both halves of a Basic pair;
- the value of every query parameter of the URL whose name reads as a credential, as written and
  decoded, and the URL's user info;
- the value of every field of the request body whose name reads as a credential. A value that is
  only inside an object with such a name, under a field of its own with an ordinary name, needs six
  characters to count.

Only an exact copy is found, and a credential written into the path of the URL has no name to be
found by, so a provider that quotes the path puts it in the stored body. That is why reading
`responseBody` needs `view_webhook_response_bodies` on top of `view_workflow_runs`, as it does for
a webhook delivery.

`requestHeaders` needs `view_webhook_response_bodies` too, and is `null` without it. A header an
operator wrote under an ordinary name is stored with its value, and reading it where it is
configured needs `manage_requests`, which this list does not ask for.

**Granted fields.** A request header whose template holds a granted field that is not Public is
stored as `[redacted]`, whatever its name, and so is a header holding `{{poll.job}}` when the
`Job` of the poll reads such a field. The URL is already cut to scheme, host and port, so a
granted value in the path or query never reaches the row, and the request body is not stored. A
response body is stored as returned: the connector's answer may quote what was sent, and it is
readable by `view_webhook_response_bodies` holders as before.

**Retention** is the webhook delivery sweep in [webhooks.md](webhooks.md): the rows are the same
document, so `Webhooks:DeliveryLogRetentionDays` removes them and
`Webhooks:ResponseBodyRetentionHours` clears their response bodies.

The rows are bounded by that sweep and by nothing else: `Webhooks:DeliveryLogRetentionDays` of
zero or less keeps them forever. There is no setting that stops response bodies being stored, as
there is none for webhooks.

**If the row cannot be written**, the send's result stands and a warning is logged with the
connector and request slugs. The write gets five seconds and a database session of its own. A send
the caller cancelled leaves no row. A send that throws before a request goes out (the database
failing while the credential is read, say) leaves a row naming the exception's type, and still
throws.

**Not recorded.** A connector test and a collection sync's fetch leave no row: a test's result is
on the connector and in the audit log, and a sync keeps its own last result. A host that registers
its own `IConnectorSender` gets no rows either.

**Inside a Conditional.** A `Request` or `Webhook` action that is a child of a `Conditional` is
handed the trigger and not the run, so its row has no `runId`, an all-zero `workflowId` and
attempt 1, and the `workflowId` and `runId` filters do not find it. `connector` and `requestSlug`
do.

**Rolling back.** A release before this one does not know the connector fields. If it runs the
retention sweep over these rows (after a rollback, or beside this release during a rolling
deploy), clearing a response body stores the row again without them, and the row then reads as a
webhook delivery in `GET /api/webhook-deliveries`.

## Aggregate queries

A query with `measures` returns figures, not rows. `POST /api/queries/{slug}/run` computes them
under the caller's own field and row rules.

- A dashboard screen's tile runs a saved aggregate for the people its roles name, as each of them, at
  `GET /api/screens/{slug}/tiles/{tile}/data` ([screens.md](screens.md#tile-data)). That route needs no
  `manage_queries`, and answers one fixed sentence in place of a refusal that names a field.
  Saving a dashboard needs `manage_queries`, since a save says what a query reads.
- An aggregate counts entries in every status, drafts and archived included, the same as the admin
  list.
- Saving checks the query under the saver's read rules, so a field the saver cannot read is refused
  by name even if the people who run it could read it.
- `range` and `groupBy` are refused on a query with no measures. `fields`, `sortField` and `limit`
  are refused on one with measures.
- A stored date with no zone, such as `2026-03-05`, is read in the site's time zone. A value that
  is not a real date is left out of buckets and ranges.
- Grouped by a date bucket, a record with no readable date is left out of the rows and of the
  totals alike, so the totals equal the sum of the rows. `week` is the ISO week in the site's time
  zone, labelled by its Monday (`2026-03-09`).
- A range names a relative window (`today`, `last7days`, `last30days`, `thismonth`, `lastmonth`,
  `thisyear`, any letter case), or `from` and `to`. A range with only a field and no bounds given
  at run time does not limit the rows. `from` and `to` in a run body move the saved range and are refused on a query
  with no range. Dates must fall in the years 2 to 9998.
- `count` with a field counts the entries where that number field is present, so the field must be
  numeric. Leave the field out to count entries.
- A reference measure counts each link. An id listed twice in a reference array counts twice.
- A query that runs past 30 seconds is refused with a reason.

## Saved queries as text

A saved query can be written as text. `POST /api/queries` takes `text` in place of the parts
(`contentType`, `filters`, `fields`, `sortField`, `limit`, and the aggregate parts), and every query
response carries the text it prints back as. Sending `text` together with any part is refused.

```
from student where Number = @data.StudentNo select Email, BirthDate, Name limit 1
from invoiceLine where Invoice = @id order by createdAt select Product.Name, Qty, Price, Total limit 200
```

- Clauses come in this order: `from`, `where` (joined with `and`, at most 10), `without`, `in <dateField>
  <range>`, `group by`, `order by <field> [desc]`, `select`, `limit`. A range is `today`, `last7Days`,
  `last30Days`, `thisMonth`, `lastMonth`, `thisYear`, or `yyyy-MM-dd to yyyy-MM-dd`.
- Operators are `=`, `!=`, `<`, `<=`, `>`, `>=` and `contains`. `contains` still matches the text
  literally, so `%`, `_` and `\` in the value are not wildcards. A number is compared as a decimal.
- A name is letters, digits and underscores, with one dot where `select` follows a reference:
  `Product.Name` reads the name of the entry the `Product` field points at. A name that is also a
  clause word is written in double quotes.
- The text is at most 2,000 characters and 50 terms. The reader is a hand-written lexer, not a
  regular expression, and nothing in it builds SQL: a value is a literal or a parameter, and a
  parameter is bound as a value.
- A refused text says where and which rule, and repeats no more than a short printable piece of
  what was written.

**Parameters.** A filter value may be `@id`, `@createdAt`, `@data.Field` or `@actions.N.name`. Only a
workflow step gives a parameter a value. The older readers (the aggregate `run` route, a request
definition, a plain preview) refuse a query that has one, by naming the filter. A saved query with no
parameters runs for every reader exactly as it did before. `POST /api/queries/{slug}/preview` takes
an optional body, `{ "parameters": { "data.StudentNo": "S-2" } }`, to try a query that has some, as
the previewing user.

**System fields.** `id`, `status`, `createdAt` and `updatedAt` can be named in `select`, `order by`
and `where` when a workflow step runs the query. `status` is filterable. A step orders by what you
gave, and the entry id breaks ties, so a `limit 1` keeps the same row every time.

When the content type declares a field whose name matches one of these case-insensitively (a field
called `Status`, say), the type's field wins everywhere: in `select`, `order by`, `where` and in
whether the query needs a value for the run. The system field of that name cannot be named then.
`status` takes one status name (`Draft`, `Published`, `Archived` or `Scheduled`, any case). A list, a number or
anything else is refused as not a status.

## Entries nothing points at (`without`)

A saved query can keep only the entries that no entry of another type points at, for example the
teachers with no time entry on a day. It is one clause, `without`, and the database answers it in one
statement (`NOT EXISTS`). Neither list is loaded.

```
from teacher without timeEntry.Teacher where Date = @data.Day select Name, Email limit 500
```

As JSON, next to the other parts of the query:

```json
{ "contentType": "teacher", "fields": ["Name"],
  "without": { "contentType": "timeEntry", "field": "Teacher",
               "filters": [{ "field": "Date", "op": "eq", "value": "2026-12-08" }] } }
```

- `without` names one other content type and the reference field on it that points at the queried
  type. At most one `without` clause, and nothing else is joined: no fields of the other type come
  back. `filters` on the other type are the same typed filters a query has (`eq`, `ne`, `lt`, `lte`,
  `gt`, `gte`, `contains`, a parameter, and `id`, `status`, `createdAt`, `updatedAt` as in a step).
  An entry of the other type that fails a filter does not count. In text, a `where` written after
  `without` belongs to it, so the query's own `where` comes first.
- Saving refuses, with a 400 that names what is wrong, an other type that does not exist or that the
  saver may not read, a field that does not exist or that the saver may not read on every entry, a
  field that is not a reference to the queried type, a filter on a field the saver may not read, and
  read rules for the other type that depend on the entry (they cannot be checked in the database).
  A reference field that holds a list works the same as one that holds one id.
- Only the entries of the other type the reader may see are counted. Another tenant's entries, an
  entry of a branch the reader does not hold, an entry whose sensitivity level the reader may not
  see, and an entry the reader's read rules hide are treated as not there. So a row that comes back
  tells the reader nothing about an entry they cannot read: a teacher whose only time entry is hidden
  from the reader comes back as having none. Archived entries count like any status unless a filter
  on `status` leaves them out, and an erased entry is gone.
- The query runs as a user: the previewing user, or the user behind a workflow event. A run with no
  reader at all, a request or a connector, refuses a query with `without`, and a Request step that
  sends the rows of one is refused when the workflow is saved. A run by the system, such as a
  scheduled step with no user behind it, reads as anonymous on both types: Public fields and
  documents only, and the other type's Read rules are not applied, the same as the queried type is
  read. An aggregate query cannot be saved with a `without`.
- A reference is matched however it was stored: lower or upper case, with or without hyphens, or in
  braces.
- Times in a `createdAt` or `updatedAt` filter are UTC.
- Cost: each page of a run scans the visible entries of the other type that pass its filters. On a
  large type, filter it, for example with a date window.
- Downgrading: a release before this one ignores `without` and returns every row, which answers the
  opposite question. An older console that saves a query it loaded drops the clause the same way.
  Remove or disable the saved queries that have a `without` before a downgrade.

## The Query workflow step

`{ "type": "Query", "parameters": { "Query": "student-by-number" }, "capture": ["Email"] }` runs a
saved query from a workflow. The first row's fields become the step's outputs, so a later step reads
`{{actions.0.Email}}`. See "Passing a value from one action to the next" in docs/workflow-runs.md.

- The query runs as the user behind the event: the one `{{...}}` reads as the actor, which is the
  event's user, else the entry's creator on `Created`, else its last editor. With nobody behind the
  event, only Public fields are read. Reads go through the same permission and sensitivity services
  as `GET /api/contents/{id}`, in the run's own tenant.
- Which fields a run may name is decided before any row is read, from the type's schema, its rules
  and the actor's rights, so a refusal never depends on which rows matched. A field the actor may
  not read fails the step with a message naming it. It is not left out. An entry the actor may not
  see at all (its sensitivity level) is left out of matching in the database query itself. An entry
  a read rule or branch rule hides is dropped as rows are paged, and `limit` counts the entries
  that were kept.
- Saving a workflow with a Query step refuses an author who may not read a field the saved query
  names. Rights that were narrowed after the save fail the run, not the save.
- The `Query` parameter is a saved query's slug. It is never filled in from entry data, so entry
  data cannot choose which query runs.
- The query's parameters are bound from the entry that fired the run and from earlier steps, as
  values. A value in the entry is never read as query text.
- A reference field is selected as `Product.Name` and its output is named `Product_Name`.
- Caps: 1,000 rows, 15 seconds on the statement, 20 selected fields, 2,000 characters a value.
  A value over the cap fails the step and is not cut. Erased entries never match.
- An aggregate query is refused: "An aggregate query computes figures for a signed-in reader and
  cannot feed a workflow."
- No match is a success with empty outputs, and the attempt's note says so.
- The run record keeps the number of rows the query returned (a limit caps it) in the attempt's
  note, and the outputs the workflow captured. The note lists no entry ids; an id is kept only if
  the query selects `id` and the workflow captures it, as an output. `GET /api/workflow-runs/{id}`
  never serves a Query step's `outputs`, for any viewer, since they are entry values read as another
  user. The next step still reads them. Rows are not kept beyond the step.

## In a config document

Saved queries are the `queries` section of a config document, a tenant bundle and a solution package, keyed by slug. The
body of a key is what `POST /api/queries` takes, less the slug, as parts or as `text`. The section needs
`manage_queries` to read and to write, and runs after `permissionRules` and before `workflows` and `screens`, so a
dashboard tile may name a query the same document creates.

- Every query is checked by the code the save route uses, in the same words, and an aggregate is checked for the
  person who applies the document. A caller that is not a signed-in person gets a refusal, so a seed file does not
  apply the section.
- An export writes the parts form, never `text`, and leaves the section out when the tenant has no query.
- A query the document leaves out is marked deleted, and a plan calls that destructive, so an apply needs
  `allowDestructive`. It can be restored. A document with no `queries` section leaves every query alone, and an empty
  section deletes them all.
- A key whose slug is a deleted query replaces it, and the plan notes that.
- A slug property inside a body is allowed only when it equals the key.
- An apply creates, changes and removes at most 500 queries together, as it takes at most 500 content types, so a section that leaves out more than that many stored queries is refused too. The plan says so. A refusal of the
  save route is shown whole, in the plan, however long it is.
- A server older than this section refuses an export that has `queries` and names the section.
- Deleting a query stops a dashboard tile, a Query step and a request definition that name it, so a plan lists
  the deletion as destructive.

## Deleting a saved query

`DELETE /api/queries/{slug}` marks the query deleted. It disappears from the list, from `GET` and
preview, and a request definition that names it reports the query as missing. It is not gone:

- `GET /api/queries?deleted=true` lists deleted queries. (It is a filter on the list, not a
  `/deleted` path, so a query slugged `deleted` is still read by `GET /api/queries/deleted`.)
- `POST /api/queries/{slug}/restore` brings one back.
- `DELETE /api/queries/{slug}/erase` removes a deleted query for good. A live query cannot be
  erased in one call.
- Saving a query over a deleted slug replaces the deleted one, as a create after a delete always
  did.

Restore and erase need the same capability as delete (`ManageQueries`). Saving, restoring and erasing
one slug run one after another. A query deleted longer than `Retention:DeletedObjectDays` (30 days by
default) is erased by the timed sweep, audited as `query.erased` with the reason `retention window`.
Roles and user groups behave the same way (docs/access-control.md), and so do connectors (above) and
request definitions (below).

## Deleting a request definition

`DELETE /api/requests/{slug}` marks the request deleted and answers 204 as it always did. It is
kept, with its slug, through a restore window, and nothing runs it while it is deleted:

- It is gone from `GET /api/requests` and `GET /api/requests/{slug}`, and the dry run answers 404.
- A Request workflow step that names it fails with "No request definition with the slug ...", as
  for a slug that never existed, and sends nothing. A collection sync that names it fails the same
  way and fetches nothing, and saving a sync that names it is refused.
- A workflow saved while the request is deleted is still checked as if the request were live: its
  saver must be able to read each connector-granted field the request names, and the refusal says
  "deleted request". A restore brings the request back under that workflow, so the check cannot wait
  for it.
- The configuration export and a plan or apply have no requests section, so there is nothing to
  leave out of them.

The routes, all behind `manage_requests`, the capability that deletes:

- `GET /api/requests?deleted=true` lists them, with `deletedAt`. It is a filter on the list, as for
  saved queries and connectors.
- `POST /api/requests/{slug}/restore` brings one back. It checks again that the connector it names
  exists and is live, and the rules a save applies to the stored values, as a save does. It answers
  400 and leaves the request deleted when either fails, so a rule tightened while the request was
  deleted is met at the restore. Restore answers 404 for a live request.
- `DELETE /api/requests/{slug}/erase` removes a deleted request for good. A live request cannot be
  erased in one call (404).

A deleted request still holds its slug. Saving a request with that slug erases the deleted one in
the same save, so a save after a delete answers as it always did and the new request has a new id.
The erase is audited as `request.erased` with the reason `slug reused`.

Save, delete, restore and erase of one slug take a lock on that tenant and slug and run one after
another, so a save that arrives while a delete is committing reads the deleted request and creates
a new one, and a restore never brings back what an erase just removed. A save and a restore also
take the lock of the connector they name, after the request's own and before they read it, so a
request cannot commit live naming a connector that was deleted at that moment.

The audit log records `request.deleted`, `request.restored` and `request.erased`. A request deleted
longer than `Retention:DeletedObjectDays` (30 days by default) is erased by the timed sweep under the
slug's lock, audited as `request.erased` with the reason `retention window`. `0` or less turns the
sweep off. See [configuration.md](configuration.md#deleted-objects).

**Rolling back.** A release before this one does not know the deleted marker, so it lists, reads
and runs a deleted request as if it were live. Erase what should stay gone before rolling back. No
index is added, so there is no migration.
