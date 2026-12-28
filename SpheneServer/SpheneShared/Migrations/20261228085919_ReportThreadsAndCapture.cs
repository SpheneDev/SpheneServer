using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class ReportThreadsAndCapture : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "capture_content_type",
                table: "community_reports",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "capture_image",
                table: "community_reports",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "content_snapshot_json",
                table: "community_reports",
                type: "character varying(16384)",
                maxLength: 16384,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "report_messages",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    community_report_id = table.Column<long>(type: "bigint", nullable: true),
                    support_report_id = table.Column<long>(type: "bigint", nullable: true),
                    author_uid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    is_staff = table.Column<bool>(type: "boolean", nullable: false),
                    body = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_report_messages", x => x.id);
                    table.ForeignKey(
                        name: "fk_report_messages_community_reports_community_report_id",
                        column: x => x.community_report_id,
                        principalTable: "community_reports",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_report_messages_support_reports_support_report_id",
                        column: x => x.support_report_id,
                        principalTable: "support_reports",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_report_messages_users_author_uid",
                        column: x => x.author_uid,
                        principalTable: "users",
                        principalColumn: "uid",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_report_messages_author_uid",
                table: "report_messages",
                column: "author_uid");

            migrationBuilder.CreateIndex(
                name: "ix_report_messages_community_report_id_created_at_utc",
                table: "report_messages",
                columns: new[] { "community_report_id", "created_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_report_messages_support_report_id_created_at_utc",
                table: "report_messages",
                columns: new[] { "support_report_id", "created_at_utc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "report_messages");

            migrationBuilder.DropColumn(
                name: "capture_content_type",
                table: "community_reports");

            migrationBuilder.DropColumn(
                name: "capture_image",
                table: "community_reports");

            migrationBuilder.DropColumn(
                name: "content_snapshot_json",
                table: "community_reports");
        }
    }
}
