ALTER TYPE role_namespace ADD VALUE 'edit_comment';

BEGIN TRANSACTION;
    INSERT INTO user_roles (user_id, namespace, tag)
        SELECT id, 'edit_comment', 'public'
        FROM users;
COMMIT;
