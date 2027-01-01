-- migrate:up

-- 1. Cached byte total of the current version of every active fileset on the song's tracks. Quota checks and the
--    song overview read this column instead of re-deriving the total from musician.file_versions on every write;
--    the writer paths refresh it (SyncUpRocks.Data.Access/Musician/SongSnapshot.cs).

ALTER TABLE musician.songs ADD COLUMN IF NOT EXISTS snapshot_total_size BIGINT NULL;

UPDATE musician.songs s
SET snapshot_total_size = COALESCE((
    SELECT SUM(latest.file_size_bytes)
    FROM musician.songs_tracks st
    INNER JOIN musician.filesets fs ON fs.id = st.fileset_id AND fs.is_deleted = FALSE
    INNER JOIN LATERAL (
        SELECT fv.file_size_bytes
        FROM musician.file_versions fv
        WHERE fv.fileset_id = fs.id
        ORDER BY fv.version_number DESC
        LIMIT 1
    ) latest ON TRUE
    WHERE st.song_id = s.id
        AND st.fileset_id IS NOT NULL
        AND latest.file_size_bytes IS NOT NULL
), 0);

-- 2. Setlist pacing lives with the setlist: per-gap break, and whether the next song is counted in.
--    Shape: {"transitions":[{"afterPosition":1,"break":true,"start":"count-in","beats":4,"bpm":120}]}

ALTER TABLE musician.setlists ADD COLUMN IF NOT EXISTS configuration JSONB NULL;

ALTER TABLE musician.setlists DROP CONSTRAINT IF EXISTS ck_setlists_configuration_object;
ALTER TABLE musician.setlists ADD CONSTRAINT ck_setlists_configuration_object
    CHECK (configuration IS NULL OR jsonb_typeof(configuration) = 'object');

-- 3. Site news. Visibility is a window, not a flag: a row is live when it has been published and NOW() falls
--    inside [show_after, stop_showing_at), with NULL meaning "open ended". Read state per user is a later table
--    (app.news_reads); nothing depends on it yet.

CREATE TABLE IF NOT EXISTS app.news (
    id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    slug                    TEXT NOT NULL,
    title                   TEXT NOT NULL,
    description_markdown    TEXT NOT NULL DEFAULT '',
    -- NULL = draft: authored but not shown to anyone.
    published_at            TIMESTAMPTZ NULL,
    -- Optional window inside the published range. NULL = no bound on that side.
    show_after              TIMESTAMPTZ NULL,
    stop_showing_at         TIMESTAMPTZ NULL,
    -- Slugs such as syncup, music, tech, gig, concert. Drives the stock icon and client-side filtering.
    categories              TEXT[] NOT NULL DEFAULT '{}',
    -- Pins an item to the top of the list (announcements that must not be missed).
    pinned                  BOOLEAN NOT NULL DEFAULT FALSE,
    -- Overrides the icon implied by the first category; an icon name, never a URL.
    icon                    TEXT NULL,
    -- Optional call to action.
    link_url                TEXT NULL,
    link_label              TEXT NULL,
    created_by              TEXT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT uq_news_slug UNIQUE (slug),
    CONSTRAINT ck_news_window CHECK (stop_showing_at IS NULL OR show_after IS NULL OR stop_showing_at > show_after),
    CONSTRAINT ck_news_slug CHECK (slug ~ '^[a-z0-9-]{1,80}$'),
    CONSTRAINT ck_news_categories CHECK (categories <@ ARRAY['syncup', 'music', 'tech', 'gig', 'concert', 'release', 'maintenance']::TEXT[])
);

CREATE INDEX IF NOT EXISTS idx_news_visibility
    ON app.news (pinned DESC, published_at DESC)
    WHERE published_at IS NOT NULL;

CREATE INDEX IF NOT EXISTS idx_news_categories ON app.news USING GIN (categories);

-- migrate:down

DROP TABLE IF EXISTS app.news;

ALTER TABLE musician.setlists DROP CONSTRAINT IF EXISTS ck_setlists_configuration_object;
ALTER TABLE musician.setlists DROP COLUMN IF EXISTS configuration;

ALTER TABLE musician.songs DROP COLUMN IF EXISTS snapshot_total_size;
