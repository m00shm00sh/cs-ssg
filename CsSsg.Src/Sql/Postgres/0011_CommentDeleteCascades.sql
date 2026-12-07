ALTER TABLE post_comments
    DROP CONSTRAINT post_comments_in_reply_to_id_fkey;

ALTER TABLE post_comments
    ADD CONSTRAINT post_comments_in_reply_to_id_fkey
        FOREIGN KEY (in_reply_to_id) REFERENCES post_comments(id) ON DELETE CASCADE;

ALTER TABLE post_comment_revisions
    DROP CONSTRAINT post_comment_revisions_comment_id_fkey;

ALTER TABLE post_comment_revisions
    ADD CONSTRAINT post_comment_revisions_comment_id_fkey
        FOREIGN KEY (comment_id) REFERENCES post_comments(id) ON DELETE CASCADE;
