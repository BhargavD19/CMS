using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthDemo.Migrations
{
    /// <inheritdoc />
    public partial class AddBrandingConfigJson : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider.Contains("MySql", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_apply_20261230120000`;");

                migrationBuilder.Sql(@"
CREATE PROCEDURE `__cms_apply_20261230120000`()
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Settings'
          AND COLUMN_NAME = 'BrandingConfigJson'
    ) THEN
        ALTER TABLE `Settings`
            ADD COLUMN `BrandingConfigJson` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;
    END IF;
END;");

                migrationBuilder.Sql("CALL `__cms_apply_20261230120000`();");
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_apply_20261230120000`;");
                return;
            }

            migrationBuilder.AddColumn<string>(
                name: "BrandingConfigJson",
                table: "Settings",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider.Contains("MySql", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_revert_20261230120000`;");

                migrationBuilder.Sql(@"
CREATE PROCEDURE `__cms_revert_20261230120000`()
BEGIN
    IF EXISTS (
        SELECT 1
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Settings'
          AND COLUMN_NAME = 'BrandingConfigJson'
    ) THEN
        ALTER TABLE `Settings`
            DROP COLUMN `BrandingConfigJson`;
    END IF;
END;");

                migrationBuilder.Sql("CALL `__cms_revert_20261230120000`();");
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_revert_20261230120000`;");
                return;
            }

            migrationBuilder.DropColumn(
                name: "BrandingConfigJson",
                table: "Settings");
        }
    }
}
