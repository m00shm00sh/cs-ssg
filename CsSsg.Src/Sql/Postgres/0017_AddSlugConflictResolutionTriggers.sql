-- Slug conflict resolution is owned by the database so that inserts and renames made outside the application
-- cannot fail on a duplicate slug. The application only reads the resolved slug back after writing.
--
-- uuidv7() is PostgreSQL 18+ and is used deliberately instead of gen_random_uuid()/uuidv4(), which produce
-- a version 4 UUID. The slug suffix must be time-ordered version 7.
--
-- The advisory transaction lock closes the check-then-insert race: concurrent writers for the same requested
-- slug serialize, and the later writer sees the committed row before appending a suffix.

CREATE FUNCTION csssg_resolve_post_slug_conflict() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_suffix text;
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended(new.slug, 0));

    IF EXISTS (SELECT 1 FROM posts WHERE slug = new.slug AND id IS DISTINCT FROM new.id) THEN
        v_suffix := '.' || replace(uuidv7()::text, '-', '');
        new.slug := left(new.slug, greatest(0, 250 - length(v_suffix))) || v_suffix;
    END IF;

    RETURN new;
END;
$$;

CREATE TRIGGER posts_resolve_slug_conflict
    BEFORE INSERT OR UPDATE OF slug ON posts
    FOR EACH ROW EXECUTE FUNCTION csssg_resolve_post_slug_conflict();

CREATE FUNCTION csssg_resolve_media_slug_conflict() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_suffix text;
    v_name text := new.slug;
    v_ext text := '';
    v_dot integer;
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended(new.slug, 0));

    IF NOT EXISTS (SELECT 1 FROM media WHERE slug = new.slug AND id IS DISTINCT FROM new.id) THEN
        RETURN new;
    END IF;

    v_suffix := '.' || replace(uuidv7()::text, '-', '');

    -- Keep a filename extension at the end, mirroring SplitFilenameComponents. A filename without an
    -- extension gets no trailing dot: "smiley" becomes "smiley.<uuid>", not "smiley.<uuid>.".
    v_dot := strpos(reverse(new.slug), '.');
    IF v_dot > 1 THEN
        v_ext := right(new.slug, v_dot);
        v_name := left(new.slug, length(new.slug) - v_dot);
    END IF;

    -- If the extension cannot fit, truncate it rather than overflowing VARCHAR(245).
    v_ext := left(v_ext, greatest(0, 245 - length(v_suffix)));
    new.slug := left(v_name, greatest(0, 245 - length(v_suffix) - length(v_ext)))
                || v_suffix || v_ext;

    RETURN new;
END;
$$;

CREATE TRIGGER media_resolve_slug_conflict
    BEFORE INSERT OR UPDATE OF slug ON media
    FOR EACH ROW EXECUTE FUNCTION csssg_resolve_media_slug_conflict();
