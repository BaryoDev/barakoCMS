-- Undoes migrations/6.0.0/854-passkeys.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: every passkey a user registered, so each of them has to register again before they
-- can sign in with one, and every challenge still open. Other ways of signing in are untouched.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-854-passkeys.sql

DROP TABLE IF EXISTS public.mt_doc_passkey_credentials;
DROP TABLE IF EXISTS public.mt_doc_passkey_challenges;
