-- Align the live database contract with the current API/frontend code.
-- Run against the SKPD multi-tenant MySQL database before enabling render-config.
-- MySQL 8, raw SQL only.

DELIMITER //

CREATE PROCEDURE add_column_if_missing(
  IN p_table_name VARCHAR(64),
  IN p_column_name VARCHAR(64),
  IN p_column_definition TEXT
)
BEGIN
  IF NOT EXISTS (
    SELECT 1
    FROM information_schema.COLUMNS
    WHERE TABLE_SCHEMA = DATABASE()
      AND TABLE_NAME = p_table_name
      AND COLUMN_NAME = p_column_name
  ) THEN
    SET @ddl = CONCAT(
      'ALTER TABLE `', p_table_name, '` ADD COLUMN `',
      p_column_name, '` ', p_column_definition
    );
    PREPARE stmt FROM @ddl;
    EXECUTE stmt;
    DEALLOCATE PREPARE stmt;
  END IF;
END//

CREATE PROCEDURE add_index_if_missing(
  IN p_table_name VARCHAR(64),
  IN p_index_name VARCHAR(64),
  IN p_index_definition TEXT
)
BEGIN
  IF NOT EXISTS (
    SELECT 1
    FROM information_schema.STATISTICS
    WHERE TABLE_SCHEMA = DATABASE()
      AND TABLE_NAME = p_table_name
      AND INDEX_NAME = p_index_name
  ) THEN
    SET @ddl = CONCAT(
      'ALTER TABLE `', p_table_name, '` ADD ',
      p_index_definition
    );
    PREPARE stmt FROM @ddl;
    EXECUTE stmt;
    DEALLOCATE PREPARE stmt;
  END IF;
END//

DELIMITER ;

CALL add_column_if_missing('menu_items', 'page_id', 'BIGINT NULL AFTER `parent_id`');
CALL add_column_if_missing('menu_items', 'item_type', 'ENUM(''url'',''page'',''route'',''external'') DEFAULT ''url'' AFTER `page_id`');
CALL add_index_if_missing('menu_items', 'page_id', 'INDEX `page_id` (`page_id`)');

CALL add_column_if_missing('skpd_hero_settings', 'height', 'VARCHAR(50) DEFAULT ''500px'' AFTER `overlay_opacity`');
CALL add_column_if_missing('skpd_hero_settings', 'background_image', 'VARCHAR(1000) NULL AFTER `subtitle`');
CALL add_column_if_missing('skpd_hero_settings', 'video_url', 'VARCHAR(1000) NULL AFTER `height`');
CALL add_column_if_missing('skpd_hero_settings', 'is_active', 'TINYINT(1) DEFAULT 1 AFTER `video_url`');
CALL add_column_if_missing('skpd_hero_settings', 'created_at', 'DATETIME DEFAULT CURRENT_TIMESTAMP AFTER `is_active`');
CALL add_column_if_missing('skpd_hero_settings', 'updated_at', 'DATETIME NULL AFTER `created_at`');

CREATE TABLE IF NOT EXISTS `skpd_hero_slides` (
  `id` INT NOT NULL AUTO_INCREMENT,
  `hero_setting_id` INT NOT NULL,
  `image_url` VARCHAR(1000) NOT NULL,
  `title` VARCHAR(255) DEFAULT NULL,
  `subtitle` VARCHAR(255) DEFAULT NULL,
  `button_text` VARCHAR(100) DEFAULT NULL,
  `button_url` VARCHAR(1000) DEFAULT NULL,
  `button_target` ENUM('_self','_blank') DEFAULT '_self',
  `text_align` ENUM('middle-left','middle-center','middle-right','bottom-left','bottom-center','bottom-right') DEFAULT 'middle-center',
  `sort_order` INT DEFAULT 0,
  `is_active` TINYINT(1) DEFAULT 1,
  `created_at` DATETIME DEFAULT CURRENT_TIMESTAMP,
  `updated_at` DATETIME DEFAULT NULL,
  PRIMARY KEY (`id`),
  KEY `hero_setting_id` (`hero_setting_id`),
  KEY `idx_skpd_hero_slides_active_order` (`hero_setting_id`,`is_active`,`sort_order`),
  CONSTRAINT `skpd_hero_slides_ibfk_1`
    FOREIGN KEY (`hero_setting_id`) REFERENCES `skpd_hero_settings` (`id`)
    ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `section_definitions` (
  `id` INT NOT NULL AUTO_INCREMENT,
  `section_code` VARCHAR(100) NOT NULL,
  `display_name` VARCHAR(150) NOT NULL,
  `renderer_key` VARCHAR(100) NOT NULL,
  `data_source_key` VARCHAR(100) NOT NULL,
  `default_limit` INT DEFAULT NULL,
  `config_schema` JSON DEFAULT NULL,
  `is_active` TINYINT(1) DEFAULT 1,
  `created_at` DATETIME DEFAULT CURRENT_TIMESTAMP,
  `updated_at` DATETIME DEFAULT NULL,
  PRIMARY KEY (`id`),
  UNIQUE KEY `section_code` (`section_code`),
  KEY `idx_section_definitions_renderer` (`renderer_key`),
  KEY `idx_section_definitions_data_source` (`data_source_key`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT INTO `section_definitions`
  (`section_code`, `display_name`, `renderer_key`, `data_source_key`, `default_limit`, `config_schema`, `is_active`)
VALUES
  ('Hero', 'Hero', 'hero_slider', 'hero', NULL, NULL, 1),
  ('Berita', 'Berita', 'news_grid', 'berita', 6, NULL, 1),
  ('Galeri', 'Galeri', 'gallery_grid', 'galeri', 9, NULL, 1),
  ('Kontak', 'Kontak', 'contact_block', 'kontak', NULL, NULL, 1),
  ('Pelayanan', 'Pelayanan', 'service_grid', 'layanan', NULL, NULL, 1),
  ('Agenda', 'Agenda', 'agenda_list', 'agenda', NULL, NULL, 1),
  ('Tentang', 'Tentang', 'about_block', 'pages', 1, NULL, 1)
ON DUPLICATE KEY UPDATE
  display_name = VALUES(display_name),
  renderer_key = VALUES(renderer_key),
  data_source_key = VALUES(data_source_key),
  default_limit = VALUES(default_limit),
  config_schema = VALUES(config_schema),
  is_active = VALUES(is_active),
  updated_at = CURRENT_TIMESTAMP;

CALL add_index_if_missing('template_sections', 'idx_template_sections_section_code', 'INDEX `idx_template_sections_section_code` (`section_code`)');

DELIMITER //

CREATE PROCEDURE lock_template_sections_contract_if_clean()
BEGIN
  IF NOT EXISTS (
    SELECT 1
    FROM `template_sections` ts
    LEFT JOIN `section_definitions` sd
      ON sd.section_code = ts.section_code
    WHERE ts.section_code IS NULL
       OR sd.id IS NULL
    LIMIT 1
  )
  AND NOT EXISTS (
    SELECT 1
    FROM (
      SELECT template_id, section_code
      FROM `template_sections`
      GROUP BY template_id, section_code
      HAVING COUNT(*) > 1
    ) duplicates
  ) THEN
    IF EXISTS (
      SELECT 1
      FROM information_schema.COLUMNS
      WHERE TABLE_SCHEMA = DATABASE()
        AND TABLE_NAME = 'template_sections'
        AND COLUMN_NAME = 'section_code'
        AND IS_NULLABLE = 'YES'
    ) THEN
      ALTER TABLE `template_sections`
        MODIFY COLUMN `section_code` VARCHAR(100) NOT NULL;
    END IF;

    IF NOT EXISTS (
      SELECT 1
      FROM information_schema.STATISTICS
      WHERE TABLE_SCHEMA = DATABASE()
        AND TABLE_NAME = 'template_sections'
        AND INDEX_NAME = 'ux_template_sections_template_code'
    ) THEN
      ALTER TABLE `template_sections`
        ADD UNIQUE KEY `ux_template_sections_template_code` (`template_id`, `section_code`);
    END IF;

    IF NOT EXISTS (
      SELECT 1
      FROM information_schema.TABLE_CONSTRAINTS
      WHERE TABLE_SCHEMA = DATABASE()
        AND TABLE_NAME = 'template_sections'
        AND CONSTRAINT_NAME = 'fk_template_sections_section_definition'
        AND CONSTRAINT_TYPE = 'FOREIGN KEY'
    ) THEN
      ALTER TABLE `template_sections`
        ADD CONSTRAINT `fk_template_sections_section_definition`
        FOREIGN KEY (`section_code`) REFERENCES `section_definitions` (`section_code`);
    END IF;
  END IF;
END//

DELIMITER ;

CALL lock_template_sections_contract_if_clean();

CALL add_column_if_missing('skpd_sections', 'section_type', 'VARCHAR(50) DEFAULT ''default'' AFTER `section_code`');
CALL add_column_if_missing('skpd_sections', 'content_data', 'JSON NULL AFTER `custom_title`');
CALL add_index_if_missing('skpd_sections', 'idx_skpd_sections_order', 'INDEX `idx_skpd_sections_order` (`skpd_id`,`is_enabled`,`sort_order`)');
CALL add_index_if_missing('skpd_sections', 'idx_skpd_sections_code', 'INDEX `idx_skpd_sections_code` (`skpd_id`,`section_code`)');

DROP PROCEDURE IF EXISTS add_column_if_missing;
DROP PROCEDURE IF EXISTS add_index_if_missing;
DROP PROCEDURE IF EXISTS lock_template_sections_contract_if_clean;
