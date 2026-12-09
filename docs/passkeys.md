# Passkeys

Sign in with a passkey, the key pair a phone, laptop or security key keeps for this site. It sits
beside passwords, sign-in codes and magic links. Passkeys are built into the core and are off until
turned on: a tenant names `passkey` in `signIn.methods`, and the default tenant, which has no policy
to name it in, needs `Passkeys:Enabled` set to `true`. An empty `signIn.methods` list does not include
`passkey`, so an upgrade adds no new way in. This page covers registering a passkey and signing in with
one. Using a passkey as a second factor is a later change.

## Setup

A passkey is bound to a relying party: an id (a host name) and the origins a browser may start from.
Both come from `App:BaseUrl`, with no extra setting. The request's `Host` header is never used, because
the caller chooses it. To set them apart:

| Setting | Meaning |
|---|---|
| `Passkeys:Enabled` | `true` turns passkeys on for the default tenant. Other tenants name `passkey` instead. |
| `Passkeys:RpId` | The relying party id, a host name. Default: the host of `App:BaseUrl`. It is used lower case, and an internationalised name as punycode. |
| `Passkeys:Origins` | The https origins that may start a ceremony, for example `https://cms.example.com`. Default: the scheme, host and port of `App:BaseUrl`. Each host is the id or a subdomain of it, and is used in its punycode form. `http` is accepted for `localhost` only. |
| `Passkeys:RpName` | The name an authenticator may show. Default: `Branding:AppName`, else `BarakoCMS`. |

Set `Passkeys:Origins` when the console is served from a host other than `App:BaseUrl`, or a browser on
that host is refused with a wrong origin. A passkey is tied to the id. Changing it strands every passkey
already registered, so set it before people register.

With no `App:BaseUrl` and no `Passkeys:RpId`, or with a setting that is not a usable value, passkeys are
unavailable: `GET /api/auth/methods` leaves `passkey` out and the routes answer 503. A bad value is logged
at start and once more when first used, with the name of the setting, and never answers an anonymous
request with a 500. An `App:BaseUrl` that is plain `http` on a host other than `localhost` counts as a bad
value when the origins come from it, since a browser runs passkeys only on https.

A tenant's `signIn.methods` cannot name `passkey` and nothing else. A passkey is added by someone who is
already signed in, so that list would leave no way in for anyone to add one, and saving it answers 400.
The default tenant has no such trap: `Passkeys:Enabled` adds passkeys to the methods it already allows.

## Register

A signed-in user registers a passkey in two calls. The tenant has to allow `passkey`. API keys and stations
are refused every passkey management route with 403, since they are not a person.

Adding and removing a passkey both need proof that the caller owns the account, because a passkey signs in
without a password and outlives a password change and a revoked refresh token, so a stolen access token
alone must not plant one or take the owner's away. The proof depends on the account:

- With MFA enrolled: a step-up token from `POST /api/auth/mfa/step-up`, sent as `X-Step-Up`. Without it
  the answer is 403 with `X-Step-Up-Required: true`.
- With a password and no MFA: `currentPassword` in the request body. A wrong or missing one answers 403.
  A wrong one counts toward the account's lock as a wrong password at sign-in does: after five the account
  is locked for 15 minutes. A right one clears the count.
- With neither: a sign-in that began no longer ago than a step-up token lasts (`Auth:StepUp:Seconds`,
  five minutes by default). The session's rows must record how and when it began, which every sign-in
  route does. A refresh keeps the original start, so an old session refreshed now does not count, and a
  session with no recorded start or method does not count either. An older session, or a token that
  carries no session, answers 403, and the person signs in again.

A locked account answers 403 with the lock message, whatever proof it sends. A refused start is audited as
`auth.passkey.registration_refused` and a refused removal as `auth.passkey.deletion_refused`, each with the
reason. No challenge is issued, and the finish call has nothing to spend without one.

A passkey that is stored ends every other session of the user, in every tenant, as turning on MFA does.
The session the request came from is kept. When the request's token carries no session, every session ends.
The owner is mailed when a passkey is added, with a line saying other
devices were signed out, and when one is removed.

1. `POST /api/auth/passkeys/register/start` with `{ "currentPassword": "..." }` (or the `X-Step-Up` header). The answer is
   `{ "options": {...}, "expiresAt": "..." }`. `options` goes to `navigator.credentials.create({ publicKey: options })`
   after the usual base64url decoding of `challenge`, `user.id` and `excludeCredentials[].id`. It asks for a
   discoverable credential with user verification, and for ES256 or RS256 keys only. `excludeCredentials` lists every
   passkey the user holds, in every tenant, so the same authenticator does not replace one.
2. `POST /api/auth/passkeys/register/finish` with `{ "name": "work laptop", "credential": {...} }`, where `credential`
   is the `toJSON()` of what the browser returned. The answer is 201 with `{ id, name, createdAt, lastUsedAt, transports }`.
   A missing or blank `name` is 400.

`GET /api/auth/passkeys` lists the caller's own passkeys in this tenant (paged, newest first) and
`DELETE /api/auth/passkeys/{id}` removes one. The removal takes the same proof as adding one: a JSON body
`{ "currentPassword": "..." }`, or the `X-Step-Up` header, or a recent sign-in. Another user's passkey, or one
in another tenant, answers 404. The credential id and the key are never returned. A proxy in front of the API
must pass DELETE bodies through, since an account without MFA has no other way to send its password.

A user who lost a device cannot remove its passkey, so an administrator does. `GET /api/users/{userId}/passkeys`
lists the user's passkeys in every tenant (`id`, `name`, `tenant`, `createdAt`, `lastUsedAt`, `transports`),
`DELETE /api/users/{userId}/passkeys/{passkeyId}` removes one and `DELETE /api/users/{userId}/passkeys` removes
all, each delete with a `{ "reason": "..." }` body. The caller needs `manage_users` in a global role and meets
the same limits as the MFA reset: not on yourself, and only a SuperAdmin acts on a user who holds a platform
role. Each removed passkey is audited as `auth.passkey.removed_by_admin` naming the administrator, in the log of
the tenant the passkey was registered in. A removal that removes any passkey signs the user out everywhere, as the
MFA reset does: their refresh tokens are revoked and access tokens issued before stop working. The owner is mailed
once, with the names of the passkeys and never the reason. A remove-all that finds none is audited once, with
`removed` 0, and revokes nothing. See `docs/access-control.md`.

A user holds up to 20 passkeys per tenant, checked at start and again at finish. Registering and deleting are
audited as `auth.passkey.registered` and `auth.passkey.deleted`. A credential id that another account already
holds is refused with the same message as any other failed registration.

## Sign in

Sign-in is usernameless: it names no user, so the browser offers the passkeys it holds for this site.

1. `POST /api/auth/passkeys/sign-in/start` with no body. The answer is `{ "options": {...}, "expiresAt": "..." }`
   for `navigator.credentials.get({ publicKey: options })`. It is the same for everyone, so it says nothing
   about who has a passkey.
2. `POST /api/auth/passkeys/sign-in/finish` with `{ "credential": {...} }`, the `toJSON()` of what the browser returned.
   The answer is the body of `POST /api/auth/otp/verify`: access and refresh tokens, or `requiresMfa` with an
   `mfaChallengeToken` when the account has MFA enrolled, to finish at `POST /api/auth/mfa/verify`.

## Rules

- A challenge works once and lives five minutes. The first finish that names it spends it, whether or not it verifies.
  A second finish with the same challenge, including one sent at the same moment, is refused.
- The server checks the signature, the origin, the relying party id, that the user was present and verified, and that
  the passkey belongs to the tenant and to the user handle it reports. A counter that does not move forward
  (when either side is non-zero) is refused and audited as `sign_count_regressed`.
- A passkey signs in to the tenant it was registered in. Another tenant is refused. A tenant that is suspended,
  archived or erased is refused.
- Every refusal at finish is a 400 with `The passkey could not be verified.` A tenant that does not name `passkey`
  answers 403 with `This tenant does not allow passkey sign-in.` on the four start and finish routes.
- After the passkey checks out, sign-in runs what the code and link routes run: a blocked account is refused and audited,
  the user must be an active member, MFA enrolment is honoured, the device gate and session
  epoch apply, and the session records `passkey` as how it began.
- Registration, removal and sign-in share the `auth` rate limit with sign-in codes.
- Only the credential id (as a unique key), the public key and the counter are stored. Challenges are swept after they expire.
  Erasing a user removes their passkeys and any open challenge, which holds the email and display name.
