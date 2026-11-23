-- Add lifecycle metadata and indexes for orphaned blob collection.
ALTER TABLE media_blobs ADD COLUMN created_at TIMESTAMP NOT NULL DEFAULT now();

CREATE INDEX media_blobs_created_at
    ON media_blobs(created_at);

-- the GC sweep correlates revisions to blobs by location
CREATE INDEX media_revisions_location
    ON media_revisions(location);

-- location is always supplied by the application now; an empty default would hide missing-location bugs
ALTER TABLE media_revisions ALTER COLUMN location DROP DEFAULT;
