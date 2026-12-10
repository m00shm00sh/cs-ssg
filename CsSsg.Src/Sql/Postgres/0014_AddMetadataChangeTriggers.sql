-- Metadata bookkeeping is enforced at the database boundary so writes made outside the application
-- cannot bypass permission-version bumps or leave gaps in tag history.
--
-- Tag replacement from the application goes through the csssg_replace_* functions below. Those
-- functions suppress the statement triggers while they apply the diff, then record one consolidated
-- history revision for the logical operation. Direct INSERT/UPDATE/DELETE statements on the tag
-- tables still fire the triggers and are recorded as their own revision.

CREATE FUNCTION csssg_metadata_actor() RETURNS uuid
    LANGUAGE sql STABLE AS
$$
SELECT NULLIF(current_setting('cs_sg.actor_id', true), '')::uuid
$$;

-- Revision and history entries are append-only. Inserts and deletes remain available; updates must not be
-- used to rewrite an existing revision or history record.
CREATE FUNCTION csssg_reject_update() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    RAISE EXCEPTION '% rows are immutable', tg_table_name
        USING ERRCODE = 'check_violation';
END;
$$;

CREATE FUNCTION csssg_record_post_tag_change(
    p_post_id uuid, p_author_id uuid, p_added text[], p_deleted text[])
    RETURNS void
    LANGUAGE plpgsql AS
$$
DECLARE
    v_rev integer;
    v_hist uuid;
BEGIN
    IF COALESCE(cardinality(p_added), 0) = 0 AND COALESCE(cardinality(p_deleted), 0) = 0 THEN
        RETURN;
    END IF;

    UPDATE posts
    SET pver = pver + 1,
        num_revs = num_revs + 1,
        latest_revision_author_id = COALESCE(p_author_id, latest_revision_author_id)
    WHERE id = p_post_id
    RETURNING num_revs INTO v_rev;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    INSERT INTO post_tag_history (post_id, author_id, rev_num)
    VALUES (p_post_id, p_author_id, v_rev)
    RETURNING id INTO v_hist;

    INSERT INTO post_tag_history_items (hist, type, tag)
    SELECT v_hist, 'add'::tag_history_item_type, tag
    FROM unnest(p_added) AS added(tag);

    INSERT INTO post_tag_history_items (hist, type, tag)
    SELECT v_hist, 'del'::tag_history_item_type, tag
    FROM unnest(p_deleted) AS deleted(tag);
END;
$$;

CREATE FUNCTION csssg_record_media_tag_change(
    p_media_id uuid, p_author_id uuid, p_added text[], p_deleted text[])
    RETURNS void
    LANGUAGE plpgsql AS
$$
DECLARE
    v_rev integer;
    v_hist uuid;
BEGIN
    IF COALESCE(cardinality(p_added), 0) = 0 AND COALESCE(cardinality(p_deleted), 0) = 0 THEN
        RETURN;
    END IF;

    UPDATE media
    SET pver = pver + 1,
        num_revs = num_revs + 1,
        latest_revision_author_id = COALESCE(p_author_id, latest_revision_author_id)
    WHERE id = p_media_id
    RETURNING num_revs INTO v_rev;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    INSERT INTO media_tag_history (media_id, author_id, rev_num)
    VALUES (p_media_id, p_author_id, v_rev)
    RETURNING id INTO v_hist;

    INSERT INTO media_tag_history_items (hist, type, tag)
    SELECT v_hist, 'add'::tag_history_item_type, tag
    FROM unnest(p_added) AS added(tag);

    INSERT INTO media_tag_history_items (hist, type, tag)
    SELECT v_hist, 'del'::tag_history_item_type, tag
    FROM unnest(p_deleted) AS deleted(tag);
END;
$$;

CREATE FUNCTION csssg_post_tags_insert_metadata() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF current_setting('cs_sg.suppress_tag_bookkeeping', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_post_tag_change(post_id, v_actor, array_agg(tag), NULL)
    FROM new_rows
    GROUP BY post_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_post_tags_update_metadata() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF EXISTS (
        SELECT 1
        FROM new_rows
        JOIN old_rows ON old_rows.id = new_rows.id
        WHERE new_rows.post_id IS DISTINCT FROM old_rows.post_id
    ) THEN
        RAISE EXCEPTION 'moving a tag between posts is not allowed'
            USING ERRCODE = 'check_violation';
    END IF;

    IF current_setting('cs_sg.suppress_tag_bookkeeping', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_post_tag_change(
        COALESCE(new_rows.post_id, old_rows.post_id),
        v_actor,
        array_agg(new_rows.tag) FILTER (WHERE new_rows.id IS NOT NULL
                                        AND new_rows.tag IS DISTINCT FROM old_rows.tag),
        array_agg(old_rows.tag) FILTER (WHERE old_rows.id IS NOT NULL
                                        AND new_rows.tag IS DISTINCT FROM old_rows.tag))
    FROM new_rows
    FULL OUTER JOIN old_rows ON old_rows.id = new_rows.id
    GROUP BY COALESCE(new_rows.post_id, old_rows.post_id)
    HAVING bool_or(new_rows.tag IS DISTINCT FROM old_rows.tag);
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_post_tags_delete_metadata() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF current_setting('cs_sg.suppress_tag_bookkeeping', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_post_tag_change(post_id, v_actor, NULL, array_agg(tag))
    FROM old_rows
    GROUP BY post_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER post_tags_insert_metadata
    AFTER INSERT ON post_tags
    REFERENCING NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_post_tags_insert_metadata();

CREATE TRIGGER post_tags_update_metadata
    AFTER UPDATE ON post_tags
    REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_post_tags_update_metadata();

CREATE TRIGGER post_tags_delete_metadata
    AFTER DELETE ON post_tags
    REFERENCING OLD TABLE AS old_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_post_tags_delete_metadata();

CREATE FUNCTION csssg_media_tags_insert_metadata() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF current_setting('cs_sg.suppress_tag_bookkeeping', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_media_tag_change(media_id, v_actor, array_agg(tag), NULL)
    FROM new_rows
    GROUP BY media_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_media_tags_update_metadata() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF EXISTS (
        SELECT 1
        FROM new_rows
        JOIN old_rows ON old_rows.id = new_rows.id
        WHERE new_rows.media_id IS DISTINCT FROM old_rows.media_id
    ) THEN
        RAISE EXCEPTION 'moving a tag between media is not allowed'
            USING ERRCODE = 'check_violation';
    END IF;

    IF current_setting('cs_sg.suppress_tag_bookkeeping', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_media_tag_change(
        COALESCE(new_rows.media_id, old_rows.media_id),
        v_actor,
        array_agg(new_rows.tag) FILTER (WHERE new_rows.id IS NOT NULL
                                        AND new_rows.tag IS DISTINCT FROM old_rows.tag),
        array_agg(old_rows.tag) FILTER (WHERE old_rows.id IS NOT NULL
                                        AND new_rows.tag IS DISTINCT FROM old_rows.tag))
    FROM new_rows
    FULL OUTER JOIN old_rows ON old_rows.id = new_rows.id
    GROUP BY COALESCE(new_rows.media_id, old_rows.media_id)
    HAVING bool_or(new_rows.tag IS DISTINCT FROM old_rows.tag);
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_media_tags_delete_metadata() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF current_setting('cs_sg.suppress_tag_bookkeeping', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_media_tag_change(media_id, v_actor, NULL, array_agg(tag))
    FROM old_rows
    GROUP BY media_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER media_tags_insert_metadata
    AFTER INSERT ON media_tags
    REFERENCING NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_media_tags_insert_metadata();

CREATE TRIGGER media_tags_update_metadata
    AFTER UPDATE ON media_tags
    REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_media_tags_update_metadata();

CREATE TRIGGER media_tags_delete_metadata
    AFTER DELETE ON media_tags
    REFERENCING OLD TABLE AS old_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_media_tags_delete_metadata();

CREATE FUNCTION csssg_posts_author_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF new.author_id IS DISTINCT FROM old.author_id THEN
        new.pver := old.pver + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE TRIGGER posts_author_pver
    BEFORE UPDATE OF author_id ON posts
    FOR EACH ROW EXECUTE FUNCTION csssg_posts_author_pver();

CREATE FUNCTION csssg_media_author_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF new.author_id IS DISTINCT FROM old.author_id THEN
        new.pver := old.pver + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE TRIGGER media_author_pver
    BEFORE UPDATE OF author_id ON media
    FOR EACH ROW EXECUTE FUNCTION csssg_media_author_pver();

CREATE FUNCTION csssg_user_roles_insert_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF current_setting('cs_sg.suppress_role_pver_bump', true) = 'on' THEN
        RETURN NULL;
    END IF;

    UPDATE users u
    SET pver = pver + 1
    FROM (SELECT DISTINCT user_id FROM new_rows) AS changed
    WHERE u.id = changed.user_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_user_roles_update_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF current_setting('cs_sg.suppress_role_pver_bump', true) = 'on' THEN
        RETURN NULL;
    END IF;

    UPDATE users u
    SET pver = pver + 1
    FROM (SELECT user_id FROM old_rows UNION SELECT user_id FROM new_rows) AS changed
    WHERE u.id = changed.user_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_user_roles_delete_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF current_setting('cs_sg.suppress_role_pver_bump', true) = 'on' THEN
        RETURN NULL;
    END IF;

    UPDATE users u
    SET pver = pver + 1
    FROM (SELECT DISTINCT user_id FROM old_rows) AS changed
    WHERE u.id = changed.user_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER user_roles_insert_pver
    AFTER INSERT ON user_roles
    REFERENCING NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_user_roles_insert_pver();

CREATE TRIGGER user_roles_update_pver
    AFTER UPDATE ON user_roles
    REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_user_roles_update_pver();

CREATE TRIGGER user_roles_delete_pver
    AFTER DELETE ON user_roles
    REFERENCING OLD TABLE AS old_rows
    FOR EACH STATEMENT EXECUTE FUNCTION csssg_user_roles_delete_pver();

CREATE FUNCTION csssg_replace_post_tags(
    p_slug text, p_expected_pver integer, p_actor uuid, p_tags text[])
    RETURNS integer
    LANGUAGE plpgsql AS
$$
DECLARE
    v_post_id uuid;
    v_pver integer;
    v_added text[];
    v_deleted text[];
BEGIN
    SELECT id, pver INTO v_post_id, v_pver
    FROM posts
    WHERE slug = p_slug
    FOR UPDATE;
    IF NOT FOUND THEN
        RETURN -1;
    END IF;
    IF v_pver <> p_expected_pver THEN
        RETURN -2;
    END IF;

    SELECT COALESCE(array_agg(added.tag), '{}'::text[])
    INTO v_added
    FROM (
        SELECT DISTINCT desired.tag
        FROM unnest(COALESCE(p_tags, '{}'::text[])) AS desired(tag)
        WHERE NOT EXISTS (
            SELECT 1
            FROM post_tags pt
            WHERE pt.post_id = v_post_id AND pt.tag = desired.tag
        )
    ) AS added;

    SELECT COALESCE(array_agg(pt.tag), '{}'::text[])
    INTO v_deleted
    FROM post_tags pt
    WHERE pt.post_id = v_post_id
      AND NOT (pt.tag = ANY(COALESCE(p_tags, '{}'::text[])));

    IF cardinality(v_added) = 0 AND cardinality(v_deleted) = 0 THEN
        RETURN v_pver;
    END IF;

    PERFORM set_config('cs_sg.suppress_tag_bookkeeping', 'on', true);
    DELETE FROM post_tags
    WHERE post_id = v_post_id AND tag = ANY(v_deleted);
    INSERT INTO post_tags (post_id, tag)
    SELECT v_post_id, added.tag
    FROM unnest(v_added) AS added(tag);
    PERFORM set_config('cs_sg.suppress_tag_bookkeeping', 'off', true);

    PERFORM csssg_record_post_tag_change(v_post_id, p_actor, v_added, v_deleted);
    RETURN v_pver + 1;
END;
$$;

CREATE FUNCTION csssg_replace_media_tags(
    p_slug text, p_expected_pver integer, p_actor uuid, p_tags text[])
    RETURNS integer
    LANGUAGE plpgsql AS
$$
DECLARE
    v_media_id uuid;
    v_pver integer;
    v_added text[];
    v_deleted text[];
BEGIN
    SELECT id, pver INTO v_media_id, v_pver
    FROM media
    WHERE slug = p_slug
    FOR UPDATE;
    IF NOT FOUND THEN
        RETURN -1;
    END IF;
    IF v_pver <> p_expected_pver THEN
        RETURN -2;
    END IF;

    SELECT COALESCE(array_agg(added.tag), '{}'::text[])
    INTO v_added
    FROM (
        SELECT DISTINCT desired.tag
        FROM unnest(COALESCE(p_tags, '{}'::text[])) AS desired(tag)
        WHERE NOT EXISTS (
            SELECT 1
            FROM media_tags mt
            WHERE mt.media_id = v_media_id AND mt.tag = desired.tag
        )
    ) AS added;

    SELECT COALESCE(array_agg(mt.tag), '{}'::text[])
    INTO v_deleted
    FROM media_tags mt
    WHERE mt.media_id = v_media_id
      AND NOT (mt.tag = ANY(COALESCE(p_tags, '{}'::text[])));

    IF cardinality(v_added) = 0 AND cardinality(v_deleted) = 0 THEN
        RETURN v_pver;
    END IF;

    PERFORM set_config('cs_sg.suppress_tag_bookkeeping', 'on', true);
    DELETE FROM media_tags
    WHERE media_id = v_media_id AND tag = ANY(v_deleted);
    INSERT INTO media_tags (media_id, tag)
    SELECT v_media_id, added.tag
    FROM unnest(v_added) AS added(tag);
    PERFORM set_config('cs_sg.suppress_tag_bookkeeping', 'off', true);

    PERFORM csssg_record_media_tag_change(v_media_id, p_actor, v_added, v_deleted);
    RETURN v_pver + 1;
END;
$$;

CREATE FUNCTION csssg_replace_user_roles(
    p_user_id uuid, p_namespaces text[], p_tags text[])
    RETURNS integer
    LANGUAGE plpgsql AS
$$
DECLARE
    v_pver integer;
    v_add_ns text[];
    v_add_tags text[];
    v_del_ns text[];
    v_del_tags text[];
BEGIN
    SELECT pver INTO v_pver
    FROM users
    WHERE id = p_user_id
    FOR UPDATE;
    IF NOT FOUND THEN
        RETURN -1;
    END IF;

    SELECT COALESCE(array_agg(added.ns ORDER BY added.ns, added.tag), '{}'::text[]),
           COALESCE(array_agg(added.tag ORDER BY added.ns, added.tag), '{}'::text[])
    INTO v_add_ns, v_add_tags
    FROM (
        SELECT DISTINCT desired.ns, desired.tag
        FROM unnest(COALESCE(p_namespaces, '{}'::text[]),
                    COALESCE(p_tags, '{}'::text[])) AS desired(ns, tag)
        WHERE NOT EXISTS (
            SELECT 1
            FROM user_roles ur
            WHERE ur.user_id = p_user_id
              AND ur.namespace = desired.ns::role_namespace
              AND ur.tag = desired.tag
        )
    ) AS added;

    SELECT COALESCE(array_agg(removed.namespace::text ORDER BY removed.namespace::text, removed.tag),
                    '{}'::text[]),
           COALESCE(array_agg(removed.tag ORDER BY removed.namespace::text, removed.tag), '{}'::text[])
    INTO v_del_ns, v_del_tags
    FROM (
        SELECT ur.namespace, ur.tag
        FROM user_roles ur
        WHERE ur.user_id = p_user_id
          AND NOT EXISTS (
              SELECT 1
              FROM unnest(COALESCE(p_namespaces, '{}'::text[]),
                          COALESCE(p_tags, '{}'::text[])) AS desired(ns, tag)
              WHERE desired.ns::role_namespace = ur.namespace
                AND desired.tag = ur.tag
          )
    ) AS removed;

    IF COALESCE(cardinality(v_add_ns), 0) = 0 AND COALESCE(cardinality(v_del_ns), 0) = 0 THEN
        RETURN v_pver;
    END IF;

    PERFORM set_config('cs_sg.suppress_role_pver_bump', 'on', true);
    DELETE FROM user_roles ur
    WHERE ur.user_id = p_user_id
      AND EXISTS (
          SELECT 1
          FROM unnest(v_del_ns, v_del_tags) AS removed(ns, tag)
          WHERE removed.ns::role_namespace = ur.namespace
            AND removed.tag = ur.tag
      );
    INSERT INTO user_roles (user_id, namespace, tag)
    SELECT p_user_id, added.ns::role_namespace, added.tag
    FROM unnest(v_add_ns, v_add_tags) AS added(ns, tag)
    ON CONFLICT (user_id, namespace, tag) DO NOTHING;
    PERFORM set_config('cs_sg.suppress_role_pver_bump', 'off', true);

    UPDATE users
    SET pver = pver + 1
    WHERE id = p_user_id
    RETURNING pver INTO v_pver;
    RETURN v_pver;
END;
$$;

CREATE TRIGGER post_tag_history_immutable_update
    BEFORE UPDATE ON post_tag_history
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER post_tag_history_items_immutable_update
    BEFORE UPDATE ON post_tag_history_items
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER media_tag_history_immutable_update
    BEFORE UPDATE ON media_tag_history
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER media_tag_history_items_immutable_update
    BEFORE UPDATE ON media_tag_history_items
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();
