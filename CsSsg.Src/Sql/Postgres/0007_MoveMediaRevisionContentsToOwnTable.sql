ALTER TABLE media_revisions ADD COLUMN location VARCHAR(255) NOT NULL DEFAULT '';

CREATE TABLE media_blobs (
    id UUID PRIMARY KEY DEFAULT gen_random_uuid() NOT NULL,
    revision_id UUID REFERENCES media_revisions,
    contents BYTEA NOT NULL
);

BEGIN TRANSACTION;
    WITH location_ids AS (
         INSERT INTO media_blobs (revision_id, contents)
             SELECT id, contents
             FROM media_revisions
             RETURNING id AS id, revision_id
        )
    MERGE INTO media_revisions
    USING location_ids
    ON media_revisions.id = location_ids.revision_id
    WHEN MATCHED THEN
        UPDATE SET location = 'dbmediastorage:' || location_ids.id::text;

COMMIT;

ALTER TABLE media_revisions DROP COLUMN contents;
ALTER TABLE media_blobs DROP COLUMN revision_id;
