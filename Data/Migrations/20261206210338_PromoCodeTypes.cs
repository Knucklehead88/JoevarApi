using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace joevarApi.Data.Migrations
{
    /// <inheritdoc />
    public partial class PromoCodeTypes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TypeId",
                table: "PromoCodes",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateTable(
                name: "PromoCodeTypes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    DiscountCents = table.Column<long>(type: "bigint", nullable: false),
                    MaxUses = table.Column<int>(type: "integer", nullable: true),
                    ExpiresOn = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PromoCodeTypes", x => x.Id);
                });

            // The codes made before types existed become "Standard": the discount set in Settings until now ($500 when not
            // set), unlimited uses, no expiry, as they worked. The old setting goes.
            migrationBuilder.Sql("""
                INSERT INTO "PromoCodeTypes" ("Id", "Name", "DiscountCents", "MaxUses", "ExpiresOn", "CreatedAt", "CreatedBy")
                SELECT '6f1d2c3a-0000-4000-8000-000000000001', 'Standard',
                    COALESCE((SELECT "Value"::bigint FROM "SiteSettings" WHERE "Key" = 'PromoDiscountCents' AND "Value" ~ '^[0-9]+$'), 50000),
                    NULL, NULL, COALESCE((SELECT min("CreatedAt") FROM "PromoCodes"), now()), NULL;
                UPDATE "PromoCodes" SET "TypeId" = '6f1d2c3a-0000-4000-8000-000000000001';
                DELETE FROM "SiteSettings" WHERE "Key" = 'PromoDiscountCents';
                """);

            migrationBuilder.CreateIndex(
                name: "IX_PromoCodes_TypeId",
                table: "PromoCodes",
                column: "TypeId");

            migrationBuilder.CreateIndex(
                name: "IX_PromoCodeTypes_CreatedAt",
                table: "PromoCodeTypes",
                column: "CreatedAt");

            migrationBuilder.AddForeignKey(
                name: "FK_PromoCodes_PromoCodeTypes_TypeId",
                table: "PromoCodes",
                column: "TypeId",
                principalTable: "PromoCodeTypes",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PromoCodes_PromoCodeTypes_TypeId",
                table: "PromoCodes");

            migrationBuilder.DropTable(
                name: "PromoCodeTypes");

            migrationBuilder.DropIndex(
                name: "IX_PromoCodes_TypeId",
                table: "PromoCodes");

            migrationBuilder.DropColumn(
                name: "TypeId",
                table: "PromoCodes");
        }
    }
}
