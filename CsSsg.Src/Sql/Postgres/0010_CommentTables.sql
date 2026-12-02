CREATE TABLE post_comments (
    id UUID PRIMARY KEY DEFAULT gen_random_uuid() NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    post_id UUID NOT NULL REFERENCES posts(id) ON DELETE CASCADE,
    in_reply_to_id UUID REFERENCES post_comments(id),
    author_id UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    latest_revision_id UUID,
    num_revs INTEGER NOT NULL DEFAULT 1 CHECK (num_revs > 0)
);

CREATE TABLE post_comment_revisions (
    id UUID PRIMARY KEY DEFAULT gen_random_uuid() NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    comment_id UUID NOT NULL REFERENCES post_comments(id),
    contents TEXT NOT NULL,
    rev_num INTEGER NOT NULL DEFAULT 1 CHECK (rev_num > 0)
);

ALTER TABLE post_comments ADD FOREIGN KEY (latest_revision_id)
    REFERENCES post_comment_revisions(id)
    DEFERRABLE INITIALLY DEFERRED;

CREATE INDEX post_comments_pid ON post_comments(post_id);
CREATE INDEX post_comments_authorid ON post_comments(author_id);
CREATE INDEX post_comment_revisions_cid ON post_comment_revisions(comment_id);

CREATE TRIGGER post_comment_set_timestamp BEFORE UPDATE ON post_comments
    FOR EACH ROW EXECUTE PROCEDURE set_timestamp();
CREATE TRIGGER post_comment_set_timestamp BEFORE UPDATE ON post_comment_revisions
    FOR EACH ROW EXECUTE PROCEDURE set_timestamp();
