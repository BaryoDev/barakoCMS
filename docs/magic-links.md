# Magic links

Sign in with a link emailed to a registered address. It sits beside sign-in codes (`/api/auth/otp/*`).

## Flow

1. `POST /api/auth/magic-link/request` with `{ "email": "..." }`. The answer is always 200 with the same message, whether or not the address is registered. A new request spends any link still outstanding for that address.
2. The user gets an email with a link to `GET /api/auth/magic-link/confirm?token=...`. The link is built from `App:BaseUrl`. Without it the email carries the bare token for a client to hand back.
3. That GET only shows a confirm button. It never signs in and never spends the link, so a mail scanner or link preview cannot use it.
4. `POST /api/auth/magic-link/confirm` with `{ "token": "..." }` (JSON or form) spends the link and returns the same body as `/api/auth/otp/verify`: access token, refresh token, or the MFA challenge when the account has MFA enrolled.

## Rules

- A link works once and lives 15 minutes. Only a hash of its secret is stored.
- A link signs in to the tenant it was requested in. Another tenant is refused.
- Two POSTs with one link sign in once. The other is refused with the same message as a bad link.
- Both routes share the `auth` rate limit with sign-in codes.
- A tenant allows links with its own sign-in method, `magic-link`. A tenant that names no methods allows links and codes. A tenant that names `magic-link` and not `otp` gets links and no codes.
- A tenant whose list names `otp` and not `magic-link` still allows links, because links were gated by `otp` before they had an id of their own. Add `magic-link` to the list to name them. There is no list that allows codes and refuses links.
- A tenant that names neither refuses the request and the confirm POST with 403 and `This tenant does not allow magic-link sign-in.` The confirm GET answers 200 with a page that says the site does not accept sign-in links, and no button, for any token. A link issued before a tenant turned links off is refused the same way and stays unspent.
- `GET /api/auth/methods` lists `magic-link` when the tenant allows links and the instance has a mail provider that delivers (not the mock). See `docs/sign-in-methods.md`.
