-- Revision counters and latest-revision pointers are maintained by the revision tables themselves.
--
-- num_revs is the shared monotonic revision sequence for a parent: tag-history revisions and content revisions
-- both draw from it. BEFORE INSERT locks the parent row and assigns the next number in that sequence. AFTER
-- INSERT points the parent at the new revision and advances num_revs. AFTER DELETE only repairs the latest
-- pointer; the sequence is deliberately not rewound.

ALTER TABLE post_revisions
    ADD CONSTRAINT post_revisions_post_rev_num_key UNIQUE (post_id, rev_num);
ALTER TABLE media_revisions
    ADD CONSTRAINT media_revisions_media_rev_num_key UNIQUE (media_id, rev_num);
ALTER TABLE post_comment_revisions
    ADD CONSTRAINT post_comment_revisions_comment_rev_num_key UNIQUE (comment_id, rev_num);

CREATE FUNCTION csssg_post_revision_before_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_num_revs integer;
BEGIN
    SELECT num_revs INTO v_num_revs
    FROM posts
    WHERE id = new.post_id
    FOR UPDATE;

    IF v_num_revs = 1
       AND NOT EXISTS (SELECT 1 FROM post_revisions WHERE post_id = new.post_id)
       AND NOT EXISTS (SELECT 1 FROM post_tag_history WHERE post_id = new.post_id) THEN
        new.rev_num := 1;
    ELSE
        new.rev_num := v_num_revs + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE FUNCTION csssg_post_revision_after_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE posts
    SET num_revs = new.rev_num,
        latest_revision_id = new.id,
        latest_revision_author_id = new.author_id
    WHERE id = new.post_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_post_revision_after_delete() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE posts p
    SET latest_revision_id = (SELECT r.id
                              FROM post_revisions r
                              WHERE r.post_id = old.post_id
                              ORDER BY r.rev_num DESC
                              LIMIT 1),
        latest_revision_author_id = (SELECT r.author_id
                                     FROM post_revisions r
                                     WHERE r.post_id = old.post_id
                                     ORDER BY r.rev_num DESC
                                     LIMIT 1)
    WHERE p.id = old.post_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER post_revisions_before_insert
    BEFORE INSERT ON post_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_post_revision_before_insert();

CREATE TRIGGER post_revisions_after_insert
    AFTER INSERT ON post_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_post_revision_after_insert();

CREATE TRIGGER post_revisions_after_delete
    AFTER DELETE ON post_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_post_revision_after_delete();

CREATE FUNCTION csssg_media_revision_before_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_num_revs integer;
BEGIN
    SELECT num_revs INTO v_num_revs
    FROM media
    WHERE id = new.media_id
    FOR UPDATE;

    IF v_num_revs = 1
       AND NOT EXISTS (SELECT 1 FROM media_revisions WHERE media_id = new.media_id)
       AND NOT EXISTS (SELECT 1 FROM media_tag_history WHERE media_id = new.media_id) THEN
        new.rev_num := 1;
    ELSE
        new.rev_num := v_num_revs + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE FUNCTION csssg_media_revision_after_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE media
    SET num_revs = new.rev_num,
        latest_revision_id = new.id,
        latest_revision_author_id = new.author_id
    WHERE id = new.media_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_media_revision_after_delete() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE media m
    SET latest_revision_id = (SELECT r.id
                              FROM media_revisions r
                              WHERE r.media_id = old.media_id
                              ORDER BY r.rev_num DESC
                              LIMIT 1),
        latest_revision_author_id = (SELECT r.author_id
                                     FROM media_revisions r
                                     WHERE r.media_id = old.media_id
                                     ORDER BY r.rev_num DESC
                                     LIMIT 1)
    WHERE m.id = old.media_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER media_revisions_before_insert
    BEFORE INSERT ON media_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_media_revision_before_insert();

CREATE TRIGGER media_revisions_after_insert
    AFTER INSERT ON media_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_media_revision_after_insert();

CREATE TRIGGER media_revisions_after_delete
    AFTER DELETE ON media_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_media_revision_after_delete();

CREATE FUNCTION csssg_comment_revision_before_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_num_revs integer;
BEGIN
    SELECT num_revs INTO v_num_revs
    FROM post_comments
    WHERE id = new.comment_id
    FOR UPDATE;

    IF v_num_revs = 1
       AND NOT EXISTS (SELECT 1 FROM post_comment_revisions WHERE comment_id = new.comment_id) THEN
        new.rev_num := 1;
    ELSE
        new.rev_num := v_num_revs + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE FUNCTION csssg_comment_revision_after_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE post_comments
    SET num_revs = new.rev_num,
        latest_revision_id = new.id
    WHERE id = new.comment_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_comment_revision_after_delete() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE post_comments c
    SET latest_revision_id = (SELECT r.id
                              FROM post_comment_revisions r
                              WHERE r.comment_id = old.comment_id
                              ORDER BY r.rev_num DESC
                              LIMIT 1)
    WHERE c.id = old.comment_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER post_comment_revisions_before_insert
    BEFORE INSERT ON post_comment_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_comment_revision_before_insert();

CREATE TRIGGER post_comment_revisions_after_insert
    AFTER INSERT ON post_comment_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_comment_revision_after_insert();

CREATE TRIGGER post_comment_revisions_after_delete
    AFTER DELETE ON post_comment_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_comment_revision_after_delete();

CREATE TRIGGER post_revisions_immutable_update
    BEFORE UPDATE ON post_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER media_revisions_immutable_update
    BEFORE UPDATE ON media_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER post_comment_revisions_immutable_update
    BEFORE UPDATE ON post_comment_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();
