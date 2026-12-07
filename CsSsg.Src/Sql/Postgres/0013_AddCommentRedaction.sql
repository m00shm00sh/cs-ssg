ALTER TABLE post_comments
    ADD COLUMN is_redacted BOOLEAN NOT NULL DEFAULT FALSE;

UPDATE post_comments c
SET is_redacted = TRUE
FROM post_comment_revisions r
WHERE r.id = c.latest_revision_id
  AND r.contents = '[redacted]';
