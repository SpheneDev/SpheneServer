using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class ContentReportsEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_community_reports_reporter_uid_target_kind_target_id",
                table: "community_reports");

            migrationBuilder.AddColumn<string>(
                name: "evidence_content_type",
                table: "community_reports",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "evidence_image",
                table: "community_reports",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "target_message_id",
                table: "community_reports",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "target_uid",
                table: "community_reports",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_community_reports_reporter_uid_target_kind_target_id_target",
                table: "community_reports",
                columns: new[] { "reporter_uid", "target_kind", "target_id", "target_uid", "target_message_id" },
                unique: true,
                filter: "state = 0")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_community_reports_target_uid_state",
                table: "community_reports",
                columns: new[] { "target_uid", "state" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_community_reports_reporter_uid_target_kind_target_id_target",
                table: "community_reports");

            migrationBuilder.DropIndex(
                name: "ix_community_reports_target_uid_state",
                table: "community_reports");

            migrationBuilder.DropColumn(
                name: "evidence_content_type",
                table: "community_reports");

            migrationBuilder.DropColumn(
                name: "evidence_image",
                table: "community_reports");

            migrationBuilder.DropColumn(
                name: "target_message_id",
                table: "community_reports");

            migrationBuilder.DropColumn(
                name: "target_uid",
                table: "community_reports");

            migrationBuilder.CreateIndex(
                name: "ix_community_reports_reporter_uid_target_kind_target_id",
                table: "community_reports",
                columns: new[] { "reporter_uid", "target_kind", "target_id" },
                unique: true,
                filter: "state = 0");
        }
    }
}
