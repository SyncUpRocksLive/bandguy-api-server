-- migrate:up

-- Baseline for the `webapi` database: idempotent copy of
-- postgres/init/20_webapi_app_schema.sql so existing volumes converge.

CREATE SCHEMA IF NOT EXISTS app;

CREATE TABLE IF NOT EXISTS app.data_protection (
    id bigint       GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    friendly_name   TEXT NOT NULL,
    xml_data        TEXT NOT NULL,
    created_at      TIMESTAMPTZ DEFAULT now()
);

-- migrate:down

-- Intentionally irreversible.
