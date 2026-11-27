-- Phase C: Subsurface Geology Basins & Industrial Facility Tables (MariaDB utf8mb4_general_ci)

CREATE TABLE IF NOT EXISTS `subsurface_deposit` (
  `deposit_id` BIGINT UNSIGNED NOT NULL,
  `basin_id` VARCHAR(64) NOT NULL,
  `landblock_id` INT UNSIGNED NOT NULL,
  `depth_m` FLOAT NOT NULL DEFAULT 0.0,
  `resource_type` VARCHAR(64) NOT NULL,
  `grade_bps` INT NOT NULL DEFAULT 5000,
  `api_gravity` FLOAT NOT NULL DEFAULT 0.0,
  `sulfur_bps` INT NOT NULL DEFAULT 0,
  `remaining_tonnes` FLOAT NOT NULL DEFAULT 0.0,
  `cored_flag` BIT(1) NOT NULL DEFAULT b'0',
  `updated_utc` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  PRIMARY KEY (`deposit_id`),
  KEY `idx_sd_basin` (`basin_id`),
  KEY `idx_sd_landblock` (`landblock_id`),
  KEY `idx_sd_resource` (`resource_type`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_general_ci;

CREATE TABLE IF NOT EXISTS `industry_facility` (
  `facility_guid` INT UNSIGNED NOT NULL,
  `wcid` INT UNSIGNED NOT NULL,
  `owner_monarch_id` INT UNSIGNED NOT NULL,
  `town_id` INT UNSIGNED NOT NULL DEFAULT 0,
  `deposit_id` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `active_recipe_id` VARCHAR(64) NOT NULL DEFAULT '',
  `power_kw` FLOAT NOT NULL DEFAULT 0.0,
  `updated_utc` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  PRIMARY KEY (`facility_guid`),
  KEY `idx_if_wcid` (`wcid`),
  KEY `idx_if_owner` (`owner_monarch_id`),
  KEY `idx_if_town` (`town_id`),
  KEY `idx_if_deposit` (`deposit_id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_general_ci;

-- Seed all 14 Dereth (8) + Dericost (6) subsurface basins (deposit_id <= 2^53 - 1)
INSERT IGNORE INTO `subsurface_deposit`
  (`deposit_id`, `basin_id`, `landblock_id`, `depth_m`, `resource_type`, `grade_bps`, `api_gravity`, `sulfur_bps`, `remaining_tonnes`, `cored_flag`)
VALUES
  (10101, 'amun_gharundim',            0x8E600001,  420.0, 'light_sweet_crude_oil',      8200, 39.5,   30, 450000.0, b'0'),
  (10102, 'amun_gharundim',            0x8F580001,   18.0, 'sulfur_silica_gas',          7800,  0.0, 9200, 180000.0, b'0'),
  (10201, 'obsidian_direlands',        0x32300001,  180.0, 'pyreal_ore',                 8500,  0.0,  120, 120000.0, b'0'),
  (10202, 'obsidian_direlands',        0x2B120001, 1650.0, 'heavy_sour_crude_oil',       7600, 21.0,  220, 380000.0, b'0'),
  (10301, 'north_direlands_esper',     0x3A9A0001,   95.0, 'iron_copper_sulfide',        7400,  0.0,  350, 520000.0, b'0'),
  (10302, 'north_direlands_esper',     0x49B70001,   28.0, 'coking_coal_limestone',      8100,  0.0,   60, 640000.0, b'0'),
  (10401, 'aluvian_heartland',         0xA9B40001,   16.0, 'bog_iron_coal',              6800,  0.0,   45, 310000.0, b'0'),
  (10501, 'sho_alluvial_marshes',      0xE74E0001,  140.0, 'kaolin_sulfur_brine',        7200,  0.0,  410, 290000.0, b'0'),
  (10601, 'frozen_north_halaetan',     0x49F00001,  240.0, 'cryo_silver_platinum',       8400,  0.0,   40,  95000.0, b'0'),
  (10602, 'frozen_north_halaetan',     0x64D50001,  980.0, 'permafrost_crude_oil',       7100, 31.0,   80, 260000.0, b'0'),
  (10701, 'offshore_vesayen_shelves',  0xE8220001, 1200.0, 'subsea_crude_oil',           7900, 36.2,   42, 510000.0, b'0'),
  (10801, 'olthoi_marae_lassel',       0x21B00001,  110.0, 'rare_earth_ore',             7000,  0.0,   90, 145000.0, b'0'),
  (10901, 'dericost_high_desert',      0xB33F8001, 1450.0, 'heavy_sour_crude_oil',       8800, 20.5,  240, 920000.0, b'0'),
  (10902, 'dericost_high_desert',      0xB53E8001,  780.0, 'light_sweet_crude_oil',      8400, 38.0,   35, 480000.0, b'0'),
  (11001, 'dericost_tresimaen',        0x937B8001,  320.0, 'volcanic_pyreal_sulfur',     8900,  0.0, 1800, 210000.0, b'0'),
  (11101, 'dericost_gelid_plateau',    0x8BCD8001,  290.0, 'platinum_ley_crystal',       9200,  0.0,   20, 130000.0, b'0'),
  (11201, 'dericost_ashatiri_lowlands',0x676B8001,   45.0, 'industrial_iron_flux_coal',  8600,  0.0,   55, 850000.0, b'0'),
  (11301, 'dericost_marshes',          0x4B3F8001,  190.0, 'alchemical_peat_brine',      7500,  0.0,  520, 240000.0, b'0'),
  (11401, 'dericost_nesortania_coast', 0x680B8001,   22.0, 'coastal_silica_limestone',   8000,  0.0,   25, 410000.0, b'0');
