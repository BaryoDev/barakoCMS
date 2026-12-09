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
| `Passkeys:RpId` | The relying party id, a host name. Default: the host of `App:BaseUrl`. |
| `Passkeys:Origins` | The https origins that may start a ceremony, for example `https://cms.example.com`. Default: the scheme, host and port of `App:BaseUrl`. Each host is the id or a subdomain of it. `http` is accepted for `localhost` only. |
| `Passkeys:RpName` | The name an authenticator may show. Default: `Branding:AppName`, else `BarakoCMS`. |

Set `Passkeys:Origins` when the console is served from a host other than `App:BaseUrl`, or a browser on
that host is refused with a wrong origin. A passkey is tied to the id. Changing it strands every passkey
already registered, so set it before people register.

With no `App:BaseUrl` and no `Passkeys:RpId`, or with a setting that is not a usable value, passkeys are
unavailable: `GET /api/auth/methods` leaves `passkey` out and the routes answer 503. A bad value is logged
at start and once more when first used, with the name of the setting, and never answers an anonymous
request with a 500.

## Register

A signed-in user registers a passkey in two calls. The tenant has to allow `passkey`. Registration is
refused to API keys and stations, since they are not a person.

Before the first call the caller proves they own the account, because a passkey signs in without a
password and outlives a password change and a revoked refresh token, so a stolen access token alone
must not plant one. The proof depends on the account:

- With MFA enrolled: a step-up token from `POST /api/auth/mfa/step-up`, sent as `X-Step-Up`. Without it
  the answer is 403 with `X-Step-Up-Required: true`.
- With a password and no MFA: `currentPassword` in the start body. A wrong or missing one answers 403.
- With neither: a sign-in that began no longer ago than a step-up token lasts (`Auth:StepUp:Seconds`,
  five minutes by default). An older session, or a token that carries no session, answers 403, and the
  person signs in again.

A refused start is audited as `auth.passkey.registration_refused`. No challenge is issued, and the finish
call has nothing to spend without one. The owner is mailed when a passkey is added and when one is removed.

1. `POST /api/auth/passkeys/register/start` with `{ "currentPassword": "..." }` (or the `X-Step-Up` header). The answer is
   `{ "options": {...}, "expiresAt": "..." }`. `options` goes to `navigator.credentials.create({ publicKey: options })`
   after the usual base64url decoding of `challenge`, `user.id` and `excludeCredentials[].id`. It asks for a
   discoverable credential with user verification, and for ES256 or RS256 keys only. `excludeCredentials` lists every
   passkey the user holds, in every tenant, so the same authenticator does not replace one.
2. `POST /api/auth/passkeys/register/finish` with `{ "name": "work laptop", "credential": {...} }`, where `credential`
   is the `toJSON()` of what the browser returned. The answer is 201 with `{ id, name, createdAt, lastUsedAt, transports }`.
   A missing or blank `name` is 400.

`GET /api/auth/passkeys` lists the caller's own passkeys in this tenant (paged, newest first) and
`DELETE /api/auth/passkeys/{id}` removes one. Another user's passkey, or one in another tenant,
answers 404. The credential id and the key are never returned.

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
- Registration and sign-in share the `auth` rate limit with sign-in codes.
- Only the credential id (as a unique key), the public key and the counter are stored. Challenges are swept after they expire.
  Erasing a user removes their passkeys and any open challenge, which holds the email and display name.
