-- FASE 4C.2B-PILOT custom CSS schema. MySQL 8.0.44 Development/QA only.
-- Preflight requires these columns/table to be absent. This migration must not
-- be silently retried or downgraded to a table-copy ALTER.

INSERT INTO `permissions` (`name`, `description`)
VALUES ('manage_custom_css', 'Validate, publish, and rollback tenant custom CSS')
ON DUPLICATE KEY UPDATE `description` = VALUES(`description`);

ALTER TABLE `skpd_templates`
  ADD COLUMN `custom_css_hash` CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER `custom_css`,
  ADD COLUMN `custom_css_version` INT NOT NULL DEFAULT 0 AFTER `custom_css_hash`,
  ADD COLUMN `custom_css_updated_at` DATETIME NULL AFTER `custom_css_version`,
  ALGORITHM=INSTANT;

CREATE TABLE `skpd_template_css_revisions` (
  `id` BIGINT NOT NULL AUTO_INCREMENT,
  `skpd_id` INT NOT NULL,
  `skpd_template_id` INT NOT NULL,
  `version` INT NOT NULL,
  `source_css` TEXT NOT NULL,
  `compiled_css` TEXT NOT NULL,
  `css_hash` CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `validation_summary` JSON NULL,
  `status` VARCHAR(30) NOT NULL,
  `created_by` BIGINT NULL,
  `created_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
  `published_at` DATETIME NULL,
  `rolled_back_from_id` BIGINT NULL,
  PRIMARY KEY (`id`),
  UNIQUE KEY `ux_css_revision_template_version` (`skpd_template_id`, `version`),
  KEY `idx_css_revision_skpd_created` (`skpd_id`, `created_at`),
  KEY `idx_css_revision_template_status` (`skpd_template_id`, `status`),
  CONSTRAINT `fk_css_revision_skpd` FOREIGN KEY (`skpd_id`) REFERENCES `skpd` (`id`),
  CONSTRAINT `fk_css_revision_template` FOREIGN KEY (`skpd_template_id`) REFERENCES `skpd_templates` (`id`) ON DELETE CASCADE,
  CONSTRAINT `fk_css_revision_creator` FOREIGN KEY (`created_by`) REFERENCES `users` (`id`) ON DELETE SET NULL,
  CONSTRAINT `fk_css_revision_rollback` FOREIGN KEY (`rolled_back_from_id`) REFERENCES `skpd_template_css_revisions` (`id`) ON DELETE SET NULL,
  CONSTRAINT `chk_css_revision_version` CHECK (`version` > 0),
  CONSTRAINT `chk_css_revision_status` CHECK (`status` IN ('published'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
