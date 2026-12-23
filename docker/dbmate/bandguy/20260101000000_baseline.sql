-- migrate:up

-- Baseline for the `bandguy` database: idempotent copy of
-- postgres/init/02_bandguy_app_schema.sql + 03_bandguy_musician_schema.sql
-- so existing volumes converge.

CREATE EXTENSION IF NOT EXISTS "pgcrypto";

CREATE SCHEMA IF NOT EXISTS app;
CREATE SCHEMA IF NOT EXISTS musician;

CREATE TABLE IF NOT EXISTS app.musicians (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    identity_provider       TEXT NOT NULL,
    external_uuid           UUID NOT NULL,
    username                TEXT NOT NULL,
    email                   TEXT NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_login              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    is_disabled             BOOLEAN NOT NULL DEFAULT FALSE,
    disabled_reason         TEXT NULL,

    CONSTRAINT uq_musician_identity_uuid UNIQUE (identity_provider, external_uuid)
);

CREATE TABLE IF NOT EXISTS app.file_providers (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name                    TEXT NOT NULL,
    type                    TEXT NOT NULL,
    configuration           JSONB NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_file_providers ON app.file_providers (LOWER(type), LOWER(name));

CREATE TABLE IF NOT EXISTS musician.filesets (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    musician_id             BIGINT NOT NULL REFERENCES app.musicians(id),
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    is_deleted              BOOLEAN NOT NULL DEFAULT FALSE
);
CREATE INDEX IF NOT EXISTS idx_filesets_user ON musician.filesets (musician_id);

CREATE TABLE IF NOT EXISTS musician.file_versions (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    fileset_id              BIGINT NOT NULL REFERENCES musician.filesets(id),
    version_number          INTEGER NOT NULL,
    file_provider_id        BIGINT NOT NULL REFERENCES app.file_providers(id),
    file_location           TEXT NOT NULL,
    file_size_bytes         BIGINT,
    content_type            TEXT,
    checksum_sha256         TEXT,
    uploaded_at             TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    UNIQUE (fileset_id, version_number)
);
CREATE INDEX IF NOT EXISTS idx_file_versions ON musician.file_versions (fileset_id, version_number DESC);

CREATE TABLE IF NOT EXISTS musician.songs (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    musician_id             BIGINT NOT NULL REFERENCES app.musicians(id),
    name                    TEXT NOT NULL,
    duration_ms             INTEGER NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    in_trash                BOOLEAN NOT NULL DEFAULT FALSE,
    configuration           JSONB NULL
);
CREATE INDEX IF NOT EXISTS idx_songs ON musician.songs (musician_id);

CREATE TABLE IF NOT EXISTS musician.songs_tracks (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    song_id                 BIGINT NOT NULL REFERENCES musician.songs(id),
    fileset_id              BIGINT NULL REFERENCES musician.filesets(id),
    name                    TEXT NOT NULL,
    type                    TEXT NOT NULL,
    format                  TEXT NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    version_number          INTEGER NULL,
    configuration           JSONB NULL
);
CREATE INDEX IF NOT EXISTS idx_songs_tracks ON musician.songs_tracks (song_id);

CREATE TABLE IF NOT EXISTS musician.setlists (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    musician_id             BIGINT NOT NULL REFERENCES app.musicians(id),
    name                    TEXT NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    UNIQUE (musician_id, name)
);
CREATE INDEX IF NOT EXISTS idx_setlists ON musician.setlists (musician_id);

CREATE TABLE IF NOT EXISTS musician.setlist_songs (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    setlist_id              BIGINT NOT NULL REFERENCES musician.setlists(id),
    song_id                 BIGINT NOT NULL REFERENCES musician.songs(id),
    set_order               INT NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_setlist_songs ON musician.setlist_songs (setlist_id);

-- migrate:down

-- Intentionally irreversible.
