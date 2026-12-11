-- User-role changes get the same append-only revision history as content tags. The admin performing the
-- change is stored in author_id; direct SQL changes use the transaction-local actor setting.

CREATE TABLE user_role_history (
    id UUID PRIMARY KEY DEFAULT gen_random_uuid() NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    user_id UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    author_id UUID REFERENCES users(id) ON DELETE SET NULL,
    rev_num INTEGER NOT NULL DEFAULT 1 CHECK (rev_num > 0),
    CONSTRAINT user_role_history_user_rev_key UNIQUE (user_id, rev_num)
);

CREATE INDEX user_role_history_userid ON user_role_history(user_id);
CREATE INDEX user_role_history_authorid ON user_role_history(author_id);

CREATE TABLE user_role_history_items (
    id UUID PRIMARY KEY DEFAULT gen_random_uuid() NOT NULL,
    type tag_history_item_type NOT NULL,
    namespace role_namespace NOT NULL,
    tag VARCHAR(256) NOT NULL,
    hist UUID NOT NULL REFERENCES user_role_history(id) ON DELETE CASCADE
);

CREATE INDEX user_role_history_item_hist ON user_role_history_items(hist);

BEGIN TRANSACTION;
    WITH histories AS (
        INSERT INTO user_role_history (user_id, author_id, rev_num, created_at, updated_at)
            SELECT u.id, NULL, u.pver, u.created_at, u.updated_at
            FROM users u
            WHERE EXISTS (SELECT 1 FROM user_roles ur WHERE ur.user_id = u.id)
            RETURNING id, user_id
    )
    INSERT INTO user_role_history_items (hist, type, namespace, tag)
        SELECT h.id, 'add', ur.namespace, ur.tag
        FROM histories h
             JOIN user_roles ur ON ur.user_id = h.user_id;
COMMIT;

CREATE FUNCTION csssg_record_user_role_change(
    p_user_id uuid,
    p_author_id uuid,
    p_added_ns text[],
    p_added_tags text[],
    p_deleted_ns text[],
    p_deleted_tags text[],
    p_bump_pver boolean)
    RETURNS integer
    LANGUAGE plpgsql AS
$$
DECLARE
    v_pver integer;
    v_rev integer;
    v_hist uuid;
BEGIN
    SELECT pver INTO v_pver
    FROM users
    WHERE id = p_user_id
    FOR UPDATE;
    IF NOT FOUND THEN
        RETURN -1;
    END IF;

    IF p_bump_pver THEN
        UPDATE users
        SET pver = pver + 1
        WHERE id = p_user_id
        RETURNING pver INTO v_rev;
    ELSE
        v_rev := v_pver;
    END IF;

    INSERT INTO user_role_history (user_id, author_id, rev_num)
    VALUES (p_user_id, p_author_id, v_rev)
    RETURNING id INTO v_hist;

    INSERT INTO user_role_history_items (hist, type, namespace, tag)
    SELECT v_hist, 'add', added.ns::role_namespace, added.tag
    FROM unnest(p_added_ns, p_added_tags) AS added(ns, tag);

    INSERT INTO user_role_history_items (hist, type, namespace, tag)
    SELECT v_hist, 'del', deleted.ns::role_namespace, deleted.tag
    FROM unnest(p_deleted_ns, p_deleted_tags) AS deleted(ns, tag);

    RETURN v_rev;
END;
$$;

-- Seed a new user's initial default roles without advancing pver beyond its initial value.
CREATE FUNCTION csssg_seed_user_role_history(p_user_id uuid, p_author_id uuid)
    RETURNS void
    LANGUAGE plpgsql AS
$$
DECLARE
    v_ns text[];
    v_tags text[];
BEGIN
    IF EXISTS (SELECT 1 FROM user_role_history WHERE user_id = p_user_id) THEN
        RETURN;
    END IF;

    SELECT array_agg(ur.namespace::text ORDER BY ur.namespace, ur.tag),
           array_agg(ur.tag ORDER BY ur.namespace, ur.tag)
    INTO v_ns, v_tags
    FROM user_roles ur
    WHERE ur.user_id = p_user_id;

    IF v_ns IS NULL THEN
        RETURN;
    END IF;

    PERFORM csssg_record_user_role_change(
        p_user_id, p_author_id, v_ns, v_tags, NULL, NULL, false);
END;
$$;

CREATE OR REPLACE FUNCTION csssg_user_roles_insert_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF current_setting('cs_sg.suppress_role_history', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_user_role_change(
        new_rows.user_id,
        v_actor,
        array_agg(new_rows.namespace::text ORDER BY new_rows.namespace, new_rows.tag),
        array_agg(new_rows.tag ORDER BY new_rows.namespace, new_rows.tag),
        NULL,
        NULL,
        current_setting('cs_sg.suppress_role_pver_bump', true) IS DISTINCT FROM 'on')
    FROM new_rows
    GROUP BY new_rows.user_id;
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION csssg_user_roles_update_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF EXISTS (
        SELECT 1
        FROM new_rows
        JOIN old_rows ON old_rows.id = new_rows.id
        WHERE new_rows.user_id IS DISTINCT FROM old_rows.user_id
    ) THEN
        RAISE EXCEPTION 'moving a role between users is not allowed'
            USING ERRCODE = 'check_violation';
    END IF;

    IF current_setting('cs_sg.suppress_role_history', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_user_role_change(
        new_rows.user_id,
        v_actor,
        array_agg(new_rows.namespace::text ORDER BY new_rows.namespace, new_rows.tag)
            FILTER (WHERE new_rows.namespace IS DISTINCT FROM old_rows.namespace
                       OR new_rows.tag IS DISTINCT FROM old_rows.tag),
        array_agg(new_rows.tag ORDER BY new_rows.namespace, new_rows.tag)
            FILTER (WHERE new_rows.namespace IS DISTINCT FROM old_rows.namespace
                       OR new_rows.tag IS DISTINCT FROM old_rows.tag),
        array_agg(old_rows.namespace::text ORDER BY old_rows.namespace, old_rows.tag)
            FILTER (WHERE new_rows.namespace IS DISTINCT FROM old_rows.namespace
                       OR new_rows.tag IS DISTINCT FROM old_rows.tag),
        array_agg(old_rows.tag ORDER BY old_rows.namespace, old_rows.tag)
            FILTER (WHERE new_rows.namespace IS DISTINCT FROM old_rows.namespace
                       OR new_rows.tag IS DISTINCT FROM old_rows.tag),
        current_setting('cs_sg.suppress_role_pver_bump', true) IS DISTINCT FROM 'on')
    FROM new_rows
    FULL OUTER JOIN old_rows ON old_rows.id = new_rows.id
    GROUP BY new_rows.user_id
    HAVING bool_or(new_rows.namespace IS DISTINCT FROM old_rows.namespace
                   OR new_rows.tag IS DISTINCT FROM old_rows.tag);
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION csssg_user_roles_delete_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_actor uuid := csssg_metadata_actor();
BEGIN
    IF current_setting('cs_sg.suppress_role_history', true) = 'on' THEN
        RETURN NULL;
    END IF;

    PERFORM csssg_record_user_role_change(
        old_rows.user_id,
        v_actor,
        NULL,
        NULL,
        array_agg(old_rows.namespace::text ORDER BY old_rows.namespace, old_rows.tag),
        array_agg(old_rows.tag ORDER BY old_rows.namespace, old_rows.tag),
        current_setting('cs_sg.suppress_role_pver_bump', true) IS DISTINCT FROM 'on')
    FROM old_rows
    GROUP BY old_rows.user_id;
    RETURN NULL;
END;
$$;

DROP FUNCTION csssg_replace_user_roles(uuid, text[], text[]);

CREATE FUNCTION csssg_replace_user_roles(
    p_user_id uuid, p_actor uuid, p_namespaces text[], p_tags text[])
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
    PERFORM set_config('cs_sg.suppress_role_history', 'on', true);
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
    PERFORM set_config('cs_sg.suppress_role_history', 'off', true);

    RETURN csssg_record_user_role_change(
        p_user_id, p_actor, v_add_ns, v_add_tags, v_del_ns, v_del_tags, true);
END;
$$;

CREATE TRIGGER user_role_history_immutable_update
    BEFORE UPDATE ON user_role_history
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER user_role_history_items_immutable_update
    BEFORE UPDATE ON user_role_history_items
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();
