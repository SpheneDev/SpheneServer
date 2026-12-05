using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class SupportReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "support_reports",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    reference_code = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    reporter_uid = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    client_generated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    client_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    format_version = table.Column<int>(type: "integer", nullable: false),
                    compression = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    compressed_payload = table.Column<byte[]>(type: "bytea", nullable: true),
                    compressed_size_bytes = table.Column<int>(type: "integer", nullable: false),
                    uncompressed_size_bytes = table.Column<int>(type: "integer", nullable: false),
                    payload_hash_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    user_note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    status = table.Column<int>(type: "integer", nullable: false),
                    reviewed_by_uid = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    reviewed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_support_reports", x => x.id);
                    table.ForeignKey(
                        name: "fk_support_reports_users_reporter_uid",
                        column: x => x.reporter_uid,
                        principalTable: "users",
                        principalColumn: "uid",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_support_reports_created_at_utc",
                table: "support_reports",
                column: "created_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_support_reports_reference_code",
                table: "support_reports",
                column: "reference_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_support_reports_reporter_uid",
                table: "support_reports",
                column: "reporter_uid");

            migrationBuilder.CreateIndex(
                name: "ix_support_reports_status_created_at_utc",
                table: "support_reports",
                columns: new[] { "status", "created_at_utc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "support_reports");
        }
    }
}
