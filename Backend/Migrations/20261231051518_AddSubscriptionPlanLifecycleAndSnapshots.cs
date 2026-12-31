using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthDemo.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionPlanLifecycleAndSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (string.Equals(migrationBuilder.ActiveProvider, "Pomelo.EntityFrameworkCore.MySql", StringComparison.Ordinal))
            {
                migrationBuilder.Sql(@"DROP PROCEDURE IF EXISTS `__ef_apply_sub_plan_lifecycle`;");
                migrationBuilder.Sql(@"
CREATE PROCEDURE `__ef_apply_sub_plan_lifecycle`()
BEGIN
    DECLARE v_count INT DEFAULT 0;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPurchases' AND COLUMN_NAME = 'PurchasedPlanName';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPurchases` ADD COLUMN `PurchasedPlanName` varchar(120) CHARACTER SET utf8mb4 NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPurchases' AND COLUMN_NAME = 'PurchasedPlanType';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPurchases` ADD COLUMN `PurchasedPlanType` varchar(30) CHARACTER SET utf8mb4 NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'Benefits';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `Benefits` longtext CHARACTER SET utf8mb4 NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'DeletedAt';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `DeletedAt` datetime(6) NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'DeletedByUserId';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `DeletedByUserId` int NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'DeletedToken';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `DeletedToken` int NOT NULL DEFAULT 0;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'IsDeleted';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `IsDeleted` tinyint(1) NOT NULL DEFAULT FALSE;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'UpdatedByUserId';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `UpdatedByUserId` int NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SubscriptionPlans' AND COLUMN_NAME = 'Version';
    IF v_count = 0 THEN
        ALTER TABLE `SubscriptionPlans` ADD COLUMN `Version` int NOT NULL DEFAULT 1;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ClinicSubscriptions' AND COLUMN_NAME = 'PurchasedBenefitsJson';
    IF v_count = 0 THEN
        ALTER TABLE `ClinicSubscriptions` ADD COLUMN `PurchasedBenefitsJson` longtext CHARACTER SET utf8mb4 NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ClinicSubscriptions' AND COLUMN_NAME = 'PurchasedDurationMonths';
    IF v_count = 0 THEN
        ALTER TABLE `ClinicSubscriptions` ADD COLUMN `PurchasedDurationMonths` int NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ClinicSubscriptions' AND COLUMN_NAME = 'PurchasedPlanName';
    IF v_count = 0 THEN
        ALTER TABLE `ClinicSubscriptions` ADD COLUMN `PurchasedPlanName` varchar(120) CHARACTER SET utf8mb4 NULL;
    END IF;

    SELECT COUNT(*) INTO v_count FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ClinicSubscriptions' AND COLUMN_NAME = 'PurchasedPlanType';
    IF v_count = 0 THEN
        ALTER TABLE `ClinicSubscriptions` ADD COLUMN `PurchasedPlanType` varchar(30) CHARACTER SET utf8mb4 NULL;
    END IF;

    SELECT COUNT(*) INTO v_count
    FROM INFORMATION_SCHEMA.STATISTICS
    WHERE TABLE_SCHEMA = DATABASE()
      AND TABLE_NAME = 'SubscriptionPlans'
      AND INDEX_NAME = 'UX_SubscriptionPlans_PlanConfig_Active'
      AND COLUMN_NAME = 'DeletedToken';

    IF v_count = 0 THEN
        SELECT COUNT(*) INTO v_count
        FROM INFORMATION_SCHEMA.STATISTICS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'SubscriptionPlans'
          AND INDEX_NAME = 'IX_SubscriptionPlans_PlanType_IncludesCms_IncludesLab_IncludesPh';

        IF v_count > 0 THEN
            DROP INDEX `IX_SubscriptionPlans_PlanType_IncludesCms_IncludesLab_IncludesPh` ON `SubscriptionPlans`;
        END IF;

        SELECT COUNT(*) INTO v_count
        FROM INFORMATION_SCHEMA.STATISTICS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'SubscriptionPlans'
          AND INDEX_NAME = 'IX_SubscriptionPlans_IncludesCms_IncludesLab_IncludesPharmacy_Du';

        IF v_count > 0 THEN
            DROP INDEX `IX_SubscriptionPlans_IncludesCms_IncludesLab_IncludesPharmacy_Du` ON `SubscriptionPlans`;
        END IF;

        SELECT COUNT(*) INTO v_count
        FROM INFORMATION_SCHEMA.STATISTICS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'SubscriptionPlans'
          AND INDEX_NAME = 'UX_SubscriptionPlans_PlanConfig_Active';

        IF v_count > 0 THEN
            DROP INDEX `UX_SubscriptionPlans_PlanConfig_Active` ON `SubscriptionPlans`;
        END IF;

        CREATE UNIQUE INDEX `UX_SubscriptionPlans_PlanConfig_Active`
            ON `SubscriptionPlans` (`PlanType`, `IncludesCms`, `IncludesLab`, `IncludesPharmacy`, `DurationMonths`, `DeletedToken`);
    END IF;
END;");
                migrationBuilder.Sql(@"CALL `__ef_apply_sub_plan_lifecycle`();");
                migrationBuilder.Sql(@"DROP PROCEDURE IF EXISTS `__ef_apply_sub_plan_lifecycle`;");
                return;
            }

            migrationBuilder.DropIndex(
                name: "IX_SubscriptionPlans_PlanType_IncludesCms_IncludesLab_IncludesPharmacy_DurationMonths",
                table: "SubscriptionPlans");

            migrationBuilder.AddColumn<string>(
                name: "PurchasedPlanName",
                table: "SubscriptionPurchases",
                type: "varchar(120)",
                maxLength: 120,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "PurchasedPlanType",
                table: "SubscriptionPurchases",
                type: "varchar(30)",
                maxLength: 30,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "Benefits",
                table: "SubscriptionPlans",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "SubscriptionPlans",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DeletedByUserId",
                table: "SubscriptionPlans",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DeletedToken",
                table: "SubscriptionPlans",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "SubscriptionPlans",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "UpdatedByUserId",
                table: "SubscriptionPlans",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "SubscriptionPlans",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "PurchasedBenefitsJson",
                table: "ClinicSubscriptions",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "PurchasedDurationMonths",
                table: "ClinicSubscriptions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PurchasedPlanName",
                table: "ClinicSubscriptions",
                type: "varchar(120)",
                maxLength: 120,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "PurchasedPlanType",
                table: "ClinicSubscriptions",
                type: "varchar(30)",
                maxLength: 30,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "UX_SubscriptionPlans_PlanConfig_Active",
                table: "SubscriptionPlans",
                columns: new[] { "PlanType", "IncludesCms", "IncludesLab", "IncludesPharmacy", "DurationMonths", "DeletedToken" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_SubscriptionPlans_PlanConfig_Active",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "PurchasedPlanName",
                table: "SubscriptionPurchases");

            migrationBuilder.DropColumn(
                name: "PurchasedPlanType",
                table: "SubscriptionPurchases");

            migrationBuilder.DropColumn(
                name: "Benefits",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "DeletedByUserId",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "DeletedToken",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "UpdatedByUserId",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "SubscriptionPlans");

            migrationBuilder.DropColumn(
                name: "PurchasedBenefitsJson",
                table: "ClinicSubscriptions");

            migrationBuilder.DropColumn(
                name: "PurchasedDurationMonths",
                table: "ClinicSubscriptions");

            migrationBuilder.DropColumn(
                name: "PurchasedPlanName",
                table: "ClinicSubscriptions");

            migrationBuilder.DropColumn(
                name: "PurchasedPlanType",
                table: "ClinicSubscriptions");

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionPlans_PlanType_IncludesCms_IncludesLab_IncludesPharmacy_DurationMonths",
                table: "SubscriptionPlans",
                columns: new[] { "PlanType", "IncludesCms", "IncludesLab", "IncludesPharmacy", "DurationMonths" },
                unique: true);
        }
    }
}
