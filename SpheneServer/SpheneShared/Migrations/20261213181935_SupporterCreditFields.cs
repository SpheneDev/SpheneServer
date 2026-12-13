using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class SupporterCreditFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "supporter_notice_for_utc",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "supporter_role_from_kofi",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "supporter_until_utc",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "kofi_payments",
                columns: table => new
                {
                    kofi_transaction_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    processed_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    discord_id = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    user_uid = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    amount = table.Column<decimal>(type: "numeric", nullable: false),
                    currency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    from_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    days_granted = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_kofi_payments", x => x.kofi_transaction_id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "kofi_payments");

            migrationBuilder.DropColumn(
                name: "supporter_notice_for_utc",
                table: "users");

            migrationBuilder.DropColumn(
                name: "supporter_role_from_kofi",
                table: "users");

            migrationBuilder.DropColumn(
                name: "supporter_until_utc",
                table: "users");
        }
    }
}
