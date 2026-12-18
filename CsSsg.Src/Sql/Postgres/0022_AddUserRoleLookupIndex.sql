-- Role-based admin user listing searches by (namespace, tag) and needs the user id for joining/ordering.
CREATE INDEX userrole_ns_tag_uid ON user_roles (namespace, tag, user_id);
