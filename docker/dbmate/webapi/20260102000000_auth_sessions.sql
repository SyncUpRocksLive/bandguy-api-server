-- migrate:up

-- ITicketStore storage. See secrets/roadmap/docs/shared/auth/session-model.md.

CREATE TABLE IF NOT EXISTS app.auth_sessions (
    id              TEXT PRIMARY KEY,
    ticket_data     BYTEA NOT NULL,
    musician_id     BIGINT NULL,
    username        TEXT NULL,
    display_name    TEXT NULL,
    user_agent      TEXT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_seen_at    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    validated_at    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    renewed_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at      TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_auth_sessions_expires ON app.auth_sessions (expires_at);
CREATE INDEX IF NOT EXISTS idx_auth_sessions_last_seen ON app.auth_sessions (last_seen_at);
CREATE INDEX IF NOT EXISTS idx_auth_sessions_musician ON app.auth_sessions (musician_id);

-- migrate:down

DROP TABLE IF EXISTS app.auth_sessions;
