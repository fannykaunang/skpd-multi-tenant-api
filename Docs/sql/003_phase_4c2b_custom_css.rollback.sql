-- Run only after rolling back backend/frontend and restoring legacy custom_css
-- from the verified private database backup.

DROP TABLE IF EXISTS `skpd_template_css_revisions`;

ALTER TABLE `skpd_templates`
  DROP COLUMN `custom_css_updated_at`,
  DROP COLUMN `custom_css_version`,
  DROP COLUMN `custom_css_hash`,
  ALGORITHM=INSTANT;

DELETE rp
FROM `role_permissions` rp
INNER JOIN `permissions` p ON p.id = rp.permission_id
WHERE p.name = 'manage_custom_css';

DELETE FROM `permissions` WHERE `name` = 'manage_custom_css';
