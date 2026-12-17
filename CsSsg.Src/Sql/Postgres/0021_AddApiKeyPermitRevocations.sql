-- API-key permit bucket names are monotonically revocable. A tombstone permanently retires a bucket name:
-- existing grants are deleted, new grants are rejected at the database boundary, and the tombstone itself
-- cannot be updated or deleted. Advisory locks keyed by the permit name serialize concurrent issue/revoke
-- so a grant cannot slip in after the tombstone commits.
CREATE TABLE api_key_permit_revocations (
    permit VARCHAR(64) PRIMARY KEY,
    revoked_at TIMESTAMP NOT NULL DEFAULT now(),
    CONSTRAINT api_key_permit_revocations_permit_canonical
        CHECK (permit ~ '^[a-z0-9]+(-[a-z0-9]+)*$')
);

CREATE FUNCTION csssg_lock_api_key_permit_revocation() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended('api_key_permit:' || NEW.permit, 0));
    RETURN NEW;
END;
$$;

CREATE FUNCTION csssg_check_api_key_permit_not_revoked() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended('api_key_permit:' || NEW.permit, 0));
    IF EXISTS (SELECT 1 FROM api_key_permit_revocations WHERE permit = NEW.permit) THEN
        RAISE EXCEPTION 'API key permit % is revoked', NEW.permit
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE FUNCTION csssg_delete_revoked_api_key_permits() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    DELETE FROM api_key_permits WHERE permit = NEW.permit;
    RETURN NEW;
END;
$$;

CREATE TRIGGER api_key_permit_revocations_lock
    BEFORE INSERT ON api_key_permit_revocations
    FOR EACH ROW EXECUTE FUNCTION csssg_lock_api_key_permit_revocation();

CREATE TRIGGER api_key_permit_revocations_delete_permits
    AFTER INSERT ON api_key_permit_revocations
    FOR EACH ROW EXECUTE FUNCTION csssg_delete_revoked_api_key_permits();

CREATE TRIGGER api_key_permit_revocations_immutable_update
    BEFORE UPDATE ON api_key_permit_revocations
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER api_key_permit_revocations_immutable_delete
    BEFORE DELETE ON api_key_permit_revocations
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();

CREATE TRIGGER api_key_permits_not_revoked
    BEFORE INSERT OR UPDATE ON api_key_permits
    FOR EACH ROW EXECUTE FUNCTION csssg_check_api_key_permit_not_revoked();
