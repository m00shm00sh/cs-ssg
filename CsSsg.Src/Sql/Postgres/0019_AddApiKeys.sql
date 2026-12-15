-- API-key identity and opt-in permit policy.
--
-- A row in api_key_permits grants the key access to one bucket/scope. Absence of a row means the key is
-- forbidden from using that permit. permit_mode='inherit' uses the owner's/default limit; permit_mode='limit'
-- supplies an explicit positive limit. Live counters remain in the application's in-memory rate limiter; these
-- tables store policy only.
CREATE TABLE api_keys (
    id UUID PRIMARY KEY DEFAULT uuidv7() NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    user_id UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    -- nullable because the creating administrator may be deleted later
    created_by UUID REFERENCES users(id) ON DELETE SET NULL,
    name VARCHAR(128) NOT NULL,
    -- non-secret display prefix; never sufficient to authenticate
    key_prefix VARCHAR(32) NOT NULL,
    -- SHA-256 of the complete token; the plaintext token is never stored
    key_hash BYTEA NOT NULL,
    expires_at TIMESTAMP DEFAULT NULL,
    revoked_at TIMESTAMP DEFAULT NULL,
    last_used_at TIMESTAMP DEFAULT NULL,
    CONSTRAINT api_keys_key_hash_key UNIQUE (key_hash),
    CONSTRAINT api_keys_key_hash_length CHECK (octet_length(key_hash) = 32),
    CONSTRAINT api_keys_name_not_blank CHECK (length(btrim(name)) > 0),
    CONSTRAINT api_keys_key_prefix_not_blank CHECK (length(btrim(key_prefix)) > 0)
);

CREATE INDEX api_keys_user_id ON api_keys (user_id);
CREATE INDEX api_keys_active_user_id ON api_keys (user_id) WHERE revoked_at IS NULL;

CREATE TRIGGER api_keys_set_timestamp BEFORE UPDATE ON api_keys
    FOR EACH ROW EXECUTE PROCEDURE set_timestamp();

CREATE TYPE api_key_permit_mode AS ENUM ('inherit', 'limit');

CREATE TABLE api_key_permits (
    api_key_id UUID NOT NULL REFERENCES api_keys(id) ON DELETE CASCADE,
    permit VARCHAR(64) NOT NULL,
    permit_mode api_key_permit_mode NOT NULL,
    permit_limit INTEGER,
    window_seconds INTEGER,
    max_batch_size INTEGER,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    PRIMARY KEY (api_key_id, permit),
    CONSTRAINT api_key_permits_permit_not_blank CHECK (length(btrim(permit)) > 0),
    CONSTRAINT api_key_permits_limit_shape CHECK (
        (permit_mode = 'inherit'
            AND permit_limit IS NULL
            AND window_seconds IS NULL)
        OR
        (permit_mode = 'limit'
            AND permit_limit IS NOT NULL
            AND permit_limit > 0
            AND window_seconds IS NOT NULL
            AND window_seconds > 0)
    ),
    CONSTRAINT api_key_permits_max_batch_size_positive CHECK (
        max_batch_size IS NULL OR max_batch_size > 0
    )
);

CREATE INDEX api_key_permits_permit ON api_key_permits (permit);

CREATE TRIGGER api_key_permits_set_timestamp BEFORE UPDATE ON api_key_permits
    FOR EACH ROW EXECUTE PROCEDURE set_timestamp();
