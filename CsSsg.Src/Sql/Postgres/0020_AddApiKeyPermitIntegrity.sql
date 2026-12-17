-- Harden API-key permits at the database boundary. Permit names are canonical lowercase bucket names
-- (lowercase ASCII letters/digits with single hyphen separators). Existing permit rows are immutable:
-- re-scoping a key replaces its permit rows in one transaction (delete + insert), while in-place updates
-- are rejected so a permit cannot be silently rewritten.
ALTER TABLE api_key_permits
    ADD CONSTRAINT api_key_permits_permit_canonical
    CHECK (permit ~ '^[a-z0-9]+(-[a-z0-9]+)*$');

CREATE TRIGGER api_key_permits_immutable_update
    BEFORE UPDATE ON api_key_permits
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();
