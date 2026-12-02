-- Transient journal of blob operations that have not yet been confirmed.
--
-- Every save records a 'pending_write' row before the blob is written; the row is removed in the same
-- transaction that commits the media metadata. Every metadata delete records 'pending_delete' rows in the
-- delete transaction; they are removed after the storage handler confirms the blob is gone.
--
-- Rows are therefore normally short-lived. A row that survives past the grace period is either an abandoned
-- save or a delete whose storage step failed, which is exactly what the blob garbage collector must retry.
CREATE TYPE inflight_blob_state AS ENUM ('pending_write', 'pending_delete');

CREATE TABLE inflight_blobs (
    location VARCHAR(255) PRIMARY KEY,
    state inflight_blob_state NOT NULL,
    started_at TIMESTAMP NOT NULL DEFAULT now()
);

-- the sweep pages by (started_at, location), so this index serves the range filter, the ordering, and the
-- keyset cursor; `state` is not a filter, so leading with it would prevent the index from satisfying the sort.
CREATE INDEX inflight_blobs_started_at_location
    ON inflight_blobs (started_at, location);

-- Seed the journal with existing database-backed blobs. Referenced rows are cleared on the first sweep;
-- unreferenced rows are collected once they are older than the grace period. This preserves the old
-- cleaner's ability to find pre-existing orphans after the switch to journal-driven collection.
-- Non-database handlers introduced later start with an empty journal.
BEGIN TRANSACTION;
    INSERT INTO inflight_blobs (location, state, started_at)
    SELECT 'dbmediastorage:' || id::text, 'pending_write', created_at
    FROM media_blobs
    ON CONFLICT (location) DO NOTHING;
COMMIT;