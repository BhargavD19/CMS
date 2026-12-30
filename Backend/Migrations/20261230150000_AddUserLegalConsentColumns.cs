using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthDemo.Migrations
{
    /// <inheritdoc />
    public partial class AddUserLegalConsentColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider.Contains("MySql", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_apply_20261230150000`;");

                migrationBuilder.Sql(@"
CREATE PROCEDURE `__cms_apply_20261230150000`()
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Users'
          AND COLUMN_NAME = 'TermsAcceptedAtUtc'
    ) THEN
        ALTER TABLE `Users`
            ADD COLUMN `TermsAcceptedAtUtc` datetime(6) NULL;
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Users'
          AND COLUMN_NAME = 'AcceptedPolicyVersion'
    ) THEN
        ALTER TABLE `Users`
            ADD COLUMN `AcceptedPolicyVersion` varchar(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;
    END IF;
END;");

                migrationBuilder.Sql("CALL `__cms_apply_20261230150000`();");
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_apply_20261230150000`;");
                return;
            }

            migrationBuilder.AddColumn<DateTime>(
                name: "TermsAcceptedAtUtc",
                table: "Users",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedPolicyVersion",
                table: "Users",
                type: "varchar(40)",
                maxLength: 40,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider.Contains("MySql", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_revert_20261230150000`;");

                migrationBuilder.Sql(@"
CREATE PROCEDURE `__cms_revert_20261230150000`()
BEGIN
    IF EXISTS (
        SELECT 1
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Users'
          AND COLUMN_NAME = 'AcceptedPolicyVersion'
    ) THEN
        ALTER TABLE `Users`
            DROP COLUMN `AcceptedPolicyVersion`;
    END IF;

    IF EXISTS (
        SELECT 1
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Users'
          AND COLUMN_NAME = 'TermsAcceptedAtUtc'
    ) THEN
        ALTER TABLE `Users`
            DROP COLUMN `TermsAcceptedAtUtc`;
    END IF;
END;");

                migrationBuilder.Sql("CALL `__cms_revert_20261230150000`();");
                migrationBuilder.Sql("DROP PROCEDURE IF EXISTS `__cms_revert_20261230150000`;");
                return;
            }

            migrationBuilder.DropColumn(
                name: "AcceptedPolicyVersion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "TermsAcceptedAtUtc",
                table: "Users");
        }
    }
}
