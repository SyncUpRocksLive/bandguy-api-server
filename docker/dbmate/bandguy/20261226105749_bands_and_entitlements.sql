-- migrate:up

-- Bands and the entitlement ledger. Entitlements are the only source of a quota tier: one active row per
-- (subject, plan), where the subject is exactly one musician account or exactly one band.
-- Tier limits themselves stay in appsettings (TierLimits:Musician|Band:<Tier>).

CREATE TABLE IF NOT EXISTS app.bands (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name                    TEXT NOT NULL,
    created_by              BIGINT NOT NULL REFERENCES app.musicians(id),
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS app.band_members (
    band_id                 BIGINT NOT NULL REFERENCES app.bands(id) ON DELETE CASCADE,
    musician_id             BIGINT NOT NULL REFERENCES app.musicians(id),
    role                    TEXT NOT NULL DEFAULT 'member',
    joined_at               TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    PRIMARY KEY (band_id, musician_id)
);

CREATE INDEX IF NOT EXISTS idx_band_members_musician ON app.band_members (musician_id);

CREATE TABLE IF NOT EXISTS app.entitlements (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    musician_id             BIGINT NULL REFERENCES app.musicians(id) ON DELETE CASCADE,
    band_id                 BIGINT NULL REFERENCES app.bands(id) ON DELETE CASCADE,
    plan                    TEXT NOT NULL,
    tier                    TEXT NOT NULL,
    status                  TEXT NOT NULL DEFAULT 'active',
    seats                   INT NULL,
    valid_from              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    valid_to                TIMESTAMPTZ NULL,
    changed_by              TEXT NULL,
    reason                  TEXT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT ck_entitlements_single_subject CHECK (num_nonnulls(musician_id, band_id) = 1),
    CONSTRAINT ck_entitlements_status CHECK (status IN ('active', 'cancelled', 'expired')),
    CONSTRAINT ck_entitlements_seats CHECK (seats IS NULL OR seats > 0)
);

-- One active purchase per subject and plan; cancelled/expired rows stay as history.
CREATE UNIQUE INDEX IF NOT EXISTS uq_entitlement_musician_plan
    ON app.entitlements (musician_id, plan)
    WHERE musician_id IS NOT NULL AND status = 'active';

CREATE UNIQUE INDEX IF NOT EXISTS uq_entitlement_band_plan
    ON app.entitlements (band_id, plan)
    WHERE band_id IS NOT NULL AND status = 'active';

-- migrate:down

DROP TABLE IF EXISTS app.entitlements;
DROP TABLE IF EXISTS app.band_members;
DROP TABLE IF EXISTS app.bands;
