-- The passkey_credentials and passkey_challenges tables, for a database that existed before they did.
--
-- A credential is one passkey a signed-in user registered: the credential id, the public key, the
-- signature counter and the tenant it was registered in. A challenge is the one-time value of a
-- registration or a sign-in, with the options sent to the browser, kept for five minutes and swept by
-- expiry. Both are global: the tenant is kept as data, so there is no tenant_id column. Empty on arrival.
--
-- CreateOnly would create them on first boot; this file exists so db-assert passes before the deploy
-- instead of reporting the tables as outstanding.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/854-passkeys.sql
--
-- Safe to run twice. rollback-854-passkeys.sql drops both tables.
-- barako:rerunnable

CREATE TABLE IF NOT EXISTS public.mt_doc_passkey_credentials (
    id                  uuid                        NOT NULL,
    data                jsonb                       NOT NULL,
    mt_last_modified    timestamp with time zone    NULL DEFAULT (transaction_timestamp()),
    mt_version          uuid                        NOT NULL DEFAULT (md5(random()::text || clock_timestamp()::text)::uuid),
    mt_dotnet_type      varchar                     NULL,
    CONSTRAINT pkey_mt_doc_passkey_credentials_id PRIMARY KEY (id)
);

-- Refuses two rows for one credential id, so a credential belongs to one user.
CREATE UNIQUE INDEX IF NOT EXISTS mt_doc_passkey_credentials_uidx_credential_id
    ON public.mt_doc_passkey_credentials USING btree ((data ->> 'CredentialId'));

CREATE INDEX IF NOT EXISTS mt_doc_passkey_credentials_idx_user_id
    ON public.mt_doc_passkey_credentials USING btree ((CAST(data ->> 'UserId' as uuid)));

CREATE INDEX IF NOT EXISTS mt_doc_passkey_credentials_idx_tenant_slug
    ON public.mt_doc_passkey_credentials USING btree ((data ->> 'TenantSlug'));

CREATE TABLE IF NOT EXISTS public.mt_doc_passkey_challenges (
    id                  varchar                     NOT NULL,
    data                jsonb                       NOT NULL,
    mt_last_modified    timestamp with time zone    NULL DEFAULT (transaction_timestamp()),
    mt_version          uuid                        NOT NULL DEFAULT (md5(random()::text || clock_timestamp()::text)::uuid),
    mt_dotnet_type      varchar                     NULL,
    CONSTRAINT pkey_mt_doc_passkey_challenges_id PRIMARY KEY (id)
);

CREATE INDEX IF NOT EXISTS mt_doc_passkey_challenges_idx_expires_at
    ON public.mt_doc_passkey_challenges USING btree ((public.mt_immutable_timestamp(data ->> 'ExpiresAt')));
