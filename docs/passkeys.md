# Passkeys

Sign in with a passkey, the key pair a phone, laptop or security key keeps for this site. It sits
beside passwords, sign-in codes and magic links. Passkeys are built into the core and a tenant turns
them on like any other method: `passkey` in `signIn.methods`, or an empty list, which allows every
built-in method. This page covers registering a passkey and signing in with one. Using a passkey as a
second factor is a later change.

## Setup

A passkey is bound to a relying party: an id (a host name) and the origins a browser may start from.
Both come from the deployment's public URL, `App:BaseUrl`, with no extra setting. To set them apart:

| Setting | Meaning |
|---|---|
| `Passkeys:RpId` | The relying party id, a host name. Default: the host of the public URL. |
| `Passkeys:Origins` | The origins that may start a ceremony, for example `https://cms.example.com`. Default: the public URL's scheme, host and port. |
| `Passkeys:RpName` | The name an authenticator may show. Default: `Branding:AppName`, else `BarakoCMS`. |

A passkey is tied to the id. Changing it strands every passkey already registered, so set it before
people register. With no public URL and neither setting, passkeys are off: `GET /api/auth/methods`
leaves `passkey` out and the routes answer 503.

## Register

A signed-in user registers a passkey in two calls. Both need the tenant to allow `passkey`.

1. `POST /api/auth/passkeys/register/start` with no body. The answer is `{ "options": {...}, "expiresAt": "..." }`.
   `options` goes to `navigator.credentials.create({ publicKey: options })` after the usual base64url decoding of
   `challenge`, `user.id` and `excludeCredentials[].id`. It asks for a discoverable credential with user verification.
2. `POST /api/auth/passkeys/register/finish` with `{ "name": "work laptop", "credential": {...} }`, where `credential`
   is the `toJSON()` of what the browser returned. The answer is 201 with `{ id, name, createdAt, lastUsedAt, transports }`.

`GET /api/auth/passkeys` lists the caller's own passkeys in this tenant (paged, newest first) and
`DELETE /api/auth/passkeys/{id}` removes one. Another user's passkey, or one in another tenant,
answers 404. The credential id and the key are never returned.

A user holds up to 20 passkeys per tenant. Registering and deleting are audited as
`auth.passkey.registered` and `auth.passkey.deleted`.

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
  A second finish with the same challenge is refused.
- The server checks the signature, the origin, the relying party id, that the user was present and verified, and that
  the passkey belongs to the tenant and to the user handle it reports. A counter that does not move forward
  (when either side is non-zero) is refused and audited as `sign_count_regressed`.
- A passkey signs in to the tenant it was registered in. Another tenant is refused.
- Every refusal at finish is a 400 with `The passkey could not be verified.` A tenant that does not allow `passkey`
  answers 403 with `This tenant does not allow passkey sign-in.` on the four start and finish routes.
- After the passkey checks out, sign-in runs what the code and link routes run: a blocked account is refused and audited,
  the tenant must be active and the user an active member, MFA enrolment is honoured, the device gate and session
  epoch apply, and the session records `passkey` as how it began.
- Registration and sign-in share the `auth` rate limit with sign-in codes.
- Only the credential id (as a unique key), the public key and the counter are stored. Challenges are swept after they expire.
