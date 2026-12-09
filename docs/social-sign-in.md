# Social sign-in: provider setup, the code handoff and Facebook data deletion

`BarakoCMS.ExternalAuth` signs people in with Google, GitHub, Facebook, LinkedIn or any OpenID
Connect provider. This page covers what to register at each provider for a public site, how a
server-side frontend finishes a sign-in with a one-time code, and the Facebook data deletion URL.
Settings for the other providers and the account-linking rules are in
`BarakoCMS.ExternalAuth/README.md`.

Set `App:BaseUrl` to the public URL of the API first. Every redirect URL below is built from it, and
a provider rejects a redirect it has not been given.

## Provider setup

| Provider | Register this redirect URL | Settings |
|---|---|---|
| Google | `{App:BaseUrl}/api/auth/google/callback` | `Google:ClientId`, `Google:ClientSecret` |
| GitHub | `{App:BaseUrl}/api/auth/github/callback` | `GitHub:ClientId`, `GitHub:ClientSecret` |
| Facebook | `{App:BaseUrl}/api/auth/facebook/callback` | `Facebook:AppId`, `Facebook:AppSecret` |

A sign-in starts at `GET /api/auth/{provider}/start?club={handle}`.

**Google.** Create an OAuth client of type Web application. Add the redirect URL under Authorized
redirect URIs. Publish the consent screen to production before a public launch.

**GitHub.** An OAuth App has exactly one callback URL. Register one OAuth App for each callback URL
you serve (for example one for production and one for staging), each with its own client id and
secret. Reusing one app across two hosts fails at the second.

**Facebook.** Add the Facebook Login product, and put the redirect URL under Valid OAuth Redirect
URIs. The start route asks for the scope `email,public_profile` and nothing else. Both are available
without App Review, so the app can go live without it. Birthday and location are opt-in: set
`Facebook:RequestBirthdayAndLocation` to `true` to also ask for `user_birthday` and `user_location`.
Those two permissions need App Review, so leave the setting off until the app has passed it.

To switch the app from Development to Live mode, Facebook requires:

- a privacy policy URL (App settings, Basic),
- the data deletion callback URL: `{App:BaseUrl}/api/auth/facebook/data-deletion`
  (App settings, Advanced, or Facebook Login settings, Data Deletion Request URL).

Facebook does not say whether an address is verified, so `Facebook:TrustUnverifiedEmail` has to be
`true` for a first Facebook sign-in to match a local user by email. Read the README before turning it
on.

## The code handoff

By default a callback redirects the browser to `{App:BaseUrl}/auth/social#token=...&refresh=...&club=...`,
or to `#mfa_challenge=...` when the account has a second factor. A fragment never reaches a server, so
a frontend that renders on the server cannot read it. Set

```json
{ "ExternalAuth": { "CodeHandoff": true } }
```

and every callback (Google, GitHub, Facebook, LinkedIn, OpenID Connect, and the MFA case) redirects
to `{App:BaseUrl}/auth/social?code={code}` instead. The URL carries only the code. The default is
`false`, so existing frontends keep working.

The frontend then calls, anonymously:

```
POST /api/auth/social/exchange
Cookie: __Host-social_device=...
X-Tenant: {club}
Content-Type: application/json

{ "code": "..." }
```

The answer is `200` with `{ "token", "refreshToken", "club" }`, or, when the account owes a second
factor, `{ "requiresMfa": true, "mfaChallengeToken", "club" }`, which is finished at
`POST /api/auth/mfa/verify` as before. The challenge token names the club it was started for, and MFA for a
sign-in into a named club is completed on that club (its host or `X-Tenant`), which the role grant already
needed; the answer's `club` field names it, and `/api/auth/mfa/verify` on another tenant answers `400`. Anything else is `400` with the same message, whatever the
reason.

A code:

- lives 60 seconds,
- works once. A second use, or the loser of two requests at the same moment, gets `400`,
- works only for the browser the sign-in started in. The start route sets the HttpOnly cookie
  `__Host-social_device` (ten minutes, Secure, `Path=/`, no `Domain`) when the handoff is on, and
  the exchange must present it. A frontend that calls from its own server forwards the browser's
  `Cookie` header, so the frontend and the API have to be reachable on the same site (a reverse
  proxy in front of both, or a shared parent domain). A code presented without the cookie, or with
  another one, is refused and is not used up. A callback that arrives without the cookie, or when
  too many codes are live, is turned back before any refresh token is issued, so a refused sign-in
  leaves none behind (if the last slot is taken between that check and the insert, the token is
  never delivered and expires unused),
- works only for the club it was started in. A caller that sends `X-Tenant` must send that club
  (compared trimmed and in lower case, and a sign-in started with no club is the `default` tenant).
  Any other value is refused like every other refusal, and the code is not used up, so the right
  caller can still use it. A caller that sends no `X-Tenant`, such as a script, is not
  checked,
- is stored as a SHA-256 hash. The tokens in the row are encrypted with a key derived from the code,
  so the table alone opens nothing, and the payload is cleared once the code is used.

Starting a sign-in stores nothing. A row exists only after a provider has vouched for a sign-in.
Expired rows are deleted in bounded batches at most once a minute, and no more than 5000 live codes
exist at once; past that a callback sends the person back to the login page to try again.

### The cookie names

The state and club cookies of the Google, GitHub, Facebook and LinkedIn start routes are
`__Host-gg_state`, `__Host-gg_club`, and the same with `gh`, `fb` and `li`, like the OpenID Connect
ones already were. They are set with `Path=/`, Secure and no `Domain`, and a callback expires them with
the same attributes. The old unprefixed names are not read, with the handoff on or off: a sign-in
started before the upgrade and finished after it lands on the login page with the link-expired message,
and the person signs in again. A cookie another subdomain plants under an old name is ignored. Under one
name the server could not tell a planted cookie from the real one: ASP.NET Core returns the last of two
cookies with the same name, and the browser decides their order.

### The device cookie name

The cookie is `__Host-social_device`. The `__Host-` prefix makes a browser refuse the cookie unless
it is Secure, has `Path=/` and no `Domain`, so a sibling subdomain cannot plant one under that name.
The start route sets all three in every environment, and the exchange expires the cookie with the same
attributes. The name `social_device` is no longer read, by the exchange or the callback, and there
is no fallback to it: the prefixed cookie is absent for anyone who is not in the middle of a
sign-in, so reading the old name when it is absent would let a planted cookie choose the device.

What to do when upgrading:

- A frontend that picks the cookie out by name must forward `__Host-social_device`. One that
  forwards the whole `Cookie` header needs no change. Ship the frontend first: one that forwards
  both names works with the old and the new API.
- A sign-in started before the API upgrade, and finished after it, is turned back (the callback
  sends the person to the login page, or the exchange answers `400`) and the person signs in
  again. This lasts as long as the old cookie does, ten minutes.
- Browsers differ on whether they store a host-prefixed cookie over plain `http` on `localhost`.
  Run local sign-in with the code handoff over `https`.

The change adds the tables `social_handoff_codes` and `facebook_deletion_requests`. Production runs
with `AutoCreate.CreateOnly`, so apply `migrations/5.5.0/1270-external-auth-social-handoff.sql`
before the deploy (`db-migrate` does it).

## Facebook data deletion

When a person removes the app from their Facebook settings, Facebook posts
`signed_request=<signature>.<payload>` as a form to `POST /api/auth/facebook/data-deletion`. The
route:

- checks the HMAC-SHA256 signature with `Facebook:AppSecret` (constant-time compare), and answers
  `400` for a missing, oversized (over 4096 characters), badly encoded, wrongly signed or
  other-algorithm request, removing nothing. A request whose `issued_at` is older than 24 hours,
  more than 5 minutes ahead of the server clock, or not a number gets the same `400`. A payload
  with no `issued_at` is still accepted, since only Facebook can sign one,
- leaves everything alone, and still answers `200`, when `issued_at` is earlier than the person's
  current Facebook link (they linked again since): no removal and no choice window. Together with
  the 24 hour limit this narrows replay of a captured body to the time after the link was made. It
  does not stop a replay inside that time (the route keeps no record of bodies it has seen), and
  a relink in the same second as the request is not told apart,
- removes that person's Facebook link (`oauth:facebook` and their Facebook id) at once,
- answers `200` with `{ "url": "{App:BaseUrl}/api/auth/facebook/data-deletion/status/{code}", "confirmation_code": "{code}" }`.

The code is 64 random hex characters. Only its SHA-256 is stored (as the document id), so the raw
code exists in Facebook's hands and nowhere else.

### When Facebook was the only way in

Another login means a non-empty password, or another linked provider identity. Magic link and email
code sign-in do not count: they work for any account with an address on file, so counting them
would leave almost no account as "Facebook only".

- With another login, the link is removed, the account stays, and the status is `completed`.
- With no other login, removing the link is the same as deleting the account, so the person gets
  the choice. The link is gone at once and the status is `awaiting_choice`, with `choiceExpiresAt`.
- `GET /api/auth/facebook/data-deletion/status/{code}` shows a small page with two buttons when the
  client sends `Accept: text/html`, and JSON otherwise. It never changes anything.
- `POST` to the same URL with `choice=delete_account` or `choice=keep_account` (form or JSON,
  anonymous) settles it. Keep gives `kept`. Delete erases the account and gives `completed`.
  Anything else is `400`.
- With no choice by `choiceExpiresAt`, an hourly sweep erases the account. The window is
  `Facebook:DeletionChoiceDays`, default `30`.
- The login state is checked again at choice time and sweep time. If the account gained a password
  or another identity, or linked Facebook again, nothing is erased and the status is `kept`.
- A successful sign-in through any provider while the request awaits a choice settles it as `kept`,
  in the same commit as the sign-in. This covers a returning person whose sign-in stores no link
  (`Facebook:TrustUnverifiedEmail` matches them by address), and a person who has reached the
  second factor step. A sign-in that is refused does not count. If a choice or the sweep settles the
  request at the same moment, one of the two wins. Before it commits, the sign-in locks the request
  row and reads the user again from the database. If the settle erased the account first, the
  sign-in is refused (the same denied result as any refusal) and stores no token, link or profile.
  If the sign-in locked first, the settle fails on the request's version and reads the winner.
- A choice after the request settled changes nothing and returns the settled status. Two choices at
  once settle once (optimistic concurrency on the request), and both callers see the winner.
  The sweep is safe to run twice or on two nodes for the same reason. It takes the oldest 100 due
  requests first. A request that fails is logged by its id (the hash of the code, no account
  details) and left as it was, and the sweep goes on with the rest.
- A settled request is kept for one year from the time it settled. The sweep then deletes it (up
  to 500 per run, oldest first), and the status page for its code answers `404`, like a code that
  never existed. A request still awaiting a choice is never deleted this way.
- A platform administrator, a SuperAdmin, or the last active admin of a tenant is never erased
  automatically. Roles and groups are looked up in every tenant, so a platform role reached
  through a group in another tenant counts. The status is `needs_admin` and the account is left
  alone. The check takes a Postgres advisory lock per tenant the person administers (in tenant
  order) and holds it until the erasure commits, so two administrators of one tenant erased at the
  same moment cannot each count the other as the one who remains.

Statuses: `completed`, `awaiting_choice`, `kept`, `needs_admin`.

### What erasure does

One transaction. The `User` row stays as a tombstone (username `erased-{id}`, email
`erased-{id}@erased.invalid`, no password, roles, groups or display name) so access tokens already
issued stop working through the session epoch and the unique username and email values are freed.

- Deleted: memberships (each tenant the account was active in gets a `tenant.member.removed` audit
  entry with no actor), API keys, tenant account manager rows, social profile (Facebook birthday,
  location, photo), external identities, MFA secret, and email codes, magic link tokens and pending
  registrations for the account's address.
- Changed: the user id is removed from user group lists, in every tenant. Refresh tokens are
  revoked (rows stay revoked, they hold no plaintext token).
- Kept: revoked token ids, audit events that name the user (the audit chain is tamper-evident), and
  plain id references in other modules (`CreatedBy` on content, stations, share links, files,
  diagnostics client errors).
- Added: one `user.erased` audit entry with the user id and a reason, and no Facebook user id.
- When a request removes a Facebook link, a `user.external_identity.removed` audit entry is written
  with no actor and the provider and reason `facebook_data_deletion` as metadata, and no Facebook
  user id.

A deletion request also clears what Facebook put in the social profile (name, photo, birthday,
location), whatever happens to the account: with another login, or while the person is still
choosing, the link and those fields go and the account stays. The profile records which fields
Facebook supplied last, so a field a later provider overwrote (Google's name, say) is left alone,
and the row is deleted only when nothing else is in it. The profile also records a hash of the
Facebook account (the same key as the link, never the raw id), so it is found and cleared even when
no link exists, which is the case when `Facebook:TrustUnverifiedEmail` signs a person in to an
account by address. A request with no link opens no choice window and does not touch the account.
Profiles written before this was recorded have no key, so a request cannot find them without a
link. When a link exists they are found through it. A profile with no field tracking is read as
follows: if Facebook wrote it last, everything in it is Facebook's; otherwise the birthday is
cleared (only Facebook supplies one) and so is the location unless GitHub wrote last (GitHub also
supplies one). Name and photo are kept, since every provider supplies them. The profile is removed
with everything else when the account is erased.

### Rate limit and settings

The exchange route and the three anonymous deletion routes each have a limit of their own, per
client address. A spent exchange limit does not touch the deletion routes, and the other way round.

| Key | Default | |
|---|---|---|
| `Social:RateLimit:PermitLimit` | `10` | Deletion routes: requests per window |
| `Social:RateLimit:WindowSeconds` | `60` | Deletion routes: window length |
| `Social:RateLimit:ExchangePermitLimit` | `300` | Exchange route: requests per window |
| `Social:RateLimit:ExchangeWindowSeconds` | `60` | Exchange route: window length |
| `Facebook:DeletionChoiceDays` | `30` | Days a person has to choose |

The exchange limit is higher because a frontend that calls the exchange from its own server makes
every visitor's call from one address. Unless forwarded headers are set up (see
`ForwardedHeaders` in `docs/deploy-on-a-managed-platform.md`), the API sees that server's address
and the whole site shares one exchange bucket: 300 sign-ins a minute at the default. Raise
`ExchangePermitLimit` for a busy site, or name the frontend's network in `ForwardedHeaders` and
forward the visitor's address, or use the renderer key as below.

A frontend that holds the renderer key (`RateLimiting:Renderer:Key`, sent as `X-Barako-Renderer-Key`)
may also send `X-Barako-Visitor-IP` with the visitor's address, as one IPv4 or IPv6 literal. The
exchange is then counted per visitor, so one visitor spending its 300 does not lock the others out.
Without the key the header is ignored and the caller's own address is counted, so nobody can pick a
bucket by changing it. A frontend with the key that sends no usable address stays on its own
address's bucket. This is the same rule other anonymous routes follow (see `docs/deploy-in-production.md`).
The deletion routes are not called by a frontend and keep counting the caller's address.

A value that is not a positive number uses the default.
