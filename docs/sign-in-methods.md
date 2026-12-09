# Sign-in methods

`GET /api/auth/methods` is anonymous and answers with the ids of the ways in this instance offers:

```json
{ "methods": ["password", "email-code", "magic-link", "passkey"] }
```

A client draws its sign-in choices from the list. It returns ids only. Labels belong to the client.
Social providers are still listed by `GET /api/auth/providers`.

## Ids

| Id | Listed when |
|---|---|
| `password` | The tenant's sign-in policy allows `password` (always, unless the tenant names methods and leaves it out). |
| `email-code` | The tenant's policy allows `otp` and the registered email provider delivers (it is not the mock). SMTP needs no API key, so a key is not the test. |
| `magic-link` | The tenant's policy allows `magic-link`, or names `otp` and leaves `magic-link` out (links were gated by `otp` before they had an id), and the registered email provider delivers. |
| `passkey` | The tenant's policy names `passkey` (an empty list does not include it) and the deployment can work out its passkey relying party (`App:BaseUrl`, or `Passkeys:RpId` and `Passkeys:Origins`). The default tenant has no policy to name it in, so it needs `Passkeys:Enabled`. See `docs/passkeys.md`. |
| any other id | A module registered an `ISignInMethod` with that `Name`. |

A module announces a method with `services.AddSingleton<ISignInMethod>(new MyMethod())`. The `Name`
is the id. It is lower case. The built-in ids (`password`, `email-code`, `otp`, `social`, `magic-link`, `passkey`) are
reserved, and a module announcing one is ignored.

On the default tenant every announced module method is listed. On any other tenant a module method
is listed only when the tenant's `signIn.methods` names it.

## Who can see it

The list reflects the requesting tenant's sign-in policy, and anyone can read it. That is inherent:
the sign-in screen needs it before anyone has signed in. A tenant slug nobody registered gets the
same list as the default tenant. The route uses the delivery rate limit, since a console calls it on
every page load.

## Stability

The ids are public API and follow the package version (DECISIONS.md D14). An id is not renamed or
removed within a major version. Adding an id is not a breaking change. `magic-link` was added this
way: a client that does not know it can ignore it, and a tenant's stored list needs no change.

## Tenant policy

A tenant's `signIn.methods` names the ways in it allows: `password`, `otp`, `social`, `magic-link`
and `passkey`, plus any id a module announces. An empty list allows every built-in method that existed before
passkeys (`password`, `otp`, `social`, `magic-link`) and not `passkey`, so a tenant stored before passkeys existed
gains no new way in when it upgrades. `magic-link` and `otp`
are separate: a tenant that names `magic-link` and not `otp` gets links and no codes. A tenant that
names `otp` and not `magic-link` keeps its links, and `magic-link` is listed for it. `passkey` is
its own id, off until named: a tenant that names `[social, passkey]` gets provider
sign-in and passkeys, and one that names `[social]`, or names nothing, is refused every passkey route with 403.
A passkey needs an active tenant. A list that names `passkey` and nothing else is refused at save with 400,
since nobody could sign in to add a passkey.

## Device approval

With a device-trust module installed, a password sign-in from an unknown device answers 200 with
`requiresDeviceApproval: true`, mails a code and returns an `approvalChallenge`. The client sends the
code and that challenge to `POST /api/auth/otp/verify`:

```json
{ "email": "ada@example.com", "code": "123456", "approvalChallenge": "<value from the login answer>" }
```

The challenge is a random value the server keeps only as a hash. A tenant that omits `otp` spends
the approval code only with it, so the mailbox alone cannot approve a device. A tenant that allows
`otp` takes the code without it, and refuses a challenge that is sent and does not match. The
challenge is trimmed like the code, and an empty one counts as none. A request that sends it is
checked against the approval code it belongs to only, so a sign-in code requested for the same
address does not get in the way.

The approval code is not a method of its own, and a tenant that omits `otp` still accepts it. A code
records its purpose, its tenant and, for an approval code, its account. A sign-in code is refused
where `otp` is omitted, and a code issued in one tenant is refused in another. Where `otp` is
omitted, every refusal at the verify route answers 403. See `docs/multi-tenancy.md`, "How members
sign in".
