-- Slug conflict resolution is owned by the database so that inserts and renames made outside the application
-- cannot fail on a duplicate slug. The application only reads the resolved slug back after writing.
--
-- uuidv7() is PostgreSQL 18+ and is used deliberately instead of gen_random_uuid()/uuidv4(), which produce
-- a version 4 UUID. The slug suffix must be time-ordered version 7.
--
-- A trigger is necessarily bound to one table, so posts and media each get a thin trigger binding. Both
-- bindings share the same implementation and pass their table-specific limits and extension behavior as
-- trigger arguments.
--
-- The advisory transaction lock closes the check-then-insert race: concurrent writers for the same requested
-- slug serialize, and the later writer sees the committed row before appending a suffix.

-- Remove the pre-deduplication triggers/functions if this migration was already applied in a development
-- database.
DROP TRIGGER IF EXISTS posts_resolve_slug_conflict ON posts;
DROP TRIGGER IF EXISTS media_resolve_slug_conflict ON media;
DROP FUNCTION IF EXISTS csssg_resolve_post_slug_conflict();
DROP FUNCTION IF EXISTS csssg_resolve_media_slug_conflict();

CREATE FUNCTION csssg_resolve_slug_conflict_v2() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_slug text := new.slug;
    v_suffix text;
    v_max_len integer := TG_ARGV[0]::integer;
    v_preserve_extension boolean := TG_ARGV[1]::boolean;
    v_exists boolean;
    v_name text := v_slug;
    v_ext text := '';
    v_dot integer;
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended(v_slug, 0));

    EXECUTE format(
        'SELECT EXISTS (SELECT 1 FROM %I.%I WHERE slug = $1 AND id IS DISTINCT FROM $2)',
        TG_TABLE_SCHEMA, TG_TABLE_NAME)
        INTO v_exists
        USING v_slug, new.id;

    IF NOT v_exists THEN
        RETURN new;
    END IF;

    v_suffix := '.' || replace(uuidv7()::text, '-', '');

    -- Keep a filename extension at the end for media. A filename without an extension gets no trailing
    -- dot: "smiley" becomes "smiley.<uuid>", not "smiley.<uuid>.".
    IF v_preserve_extension THEN
        v_dot := strpos(reverse(v_slug), '.');
        IF v_dot > 1 THEN
            v_ext := right(v_slug, v_dot);
            v_name := left(v_slug, length(v_slug) - v_dot);
        END IF;
    END IF;

    -- If the extension cannot fit, truncate it rather than overflowing the slug column.
    v_ext := left(v_ext, greatest(0, v_max_len - length(v_suffix)));
    new.slug := left(v_name, greatest(0, v_max_len - length(v_suffix) - length(v_ext)))
                || v_suffix || v_ext;

    RETURN new;
END;
$$;

CREATE TRIGGER posts_resolve_slug_conflict_v2
    BEFORE INSERT OR UPDATE OF slug ON posts
    FOR EACH ROW EXECUTE FUNCTION csssg_resolve_slug_conflict_v2(250, false);

CREATE TRIGGER media_resolve_slug_conflict_v2
    BEFORE INSERT OR UPDATE OF slug ON media
    FOR EACH ROW EXECUTE FUNCTION csssg_resolve_slug_conflict_v2(245, true);
