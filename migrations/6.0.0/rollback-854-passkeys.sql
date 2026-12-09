-- Undoes migrations/6.0.0/854-passkeys.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: every passkey a user registered, so each of them has to register again before they
-- can sign in with one, and every challenge still open. Other ways of signing in are untouched.
--
-- BEFORE YOU RUN IT ON AN OLDER HOST: a tenant whose signIn.methods names only passkey (or only passkey
-- and a method an older host does not know) has no way left to sign in once the passkeys are gone,
-- and an older host rejects the unknown id "passkey" when that tenant is saved. Add password, otp or
-- magic-link to such a tenant's list first. A tenant with an empty list is unaffected, since an empty
-- list never included passkey.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-854-passkeys.sql

DROP TABLE IF EXISTS public.mt_doc_passkey_credentials;
DROP TABLE IF EXISTS public.mt_doc_passkey_challenges;
