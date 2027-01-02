using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class GalleryImageViews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "view_count",
                table: "user_profile_gallery_images",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "view_count",
                table: "syncshell_community_gallery",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "syncshell_community_gallery_image_views",
                columns: table => new
                {
                    image_id = table.Column<long>(type: "bigint", nullable: false),
                    user_uid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    group_gid = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    viewed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_syncshell_community_gallery_image_views", x => new { x.image_id, x.user_uid });
                    table.ForeignKey(
                        name: "fk_syncshell_community_gallery_image_views_groups_group_gid",
                        column: x => x.group_gid,
                        principalTable: "groups",
                        principalColumn: "gid");
                    table.ForeignKey(
                        name: "fk_syncshell_community_gallery_image_views_syncshell_community",
                        column: x => x.image_id,
                        principalTable: "syncshell_community_gallery",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_profile_gallery_image_views",
                columns: table => new
                {
                    image_id = table.Column<long>(type: "bigint", nullable: false),
                    viewer_uid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    viewed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_profile_gallery_image_views", x => new { x.image_id, x.viewer_uid });
                    table.ForeignKey(
                        name: "fk_user_profile_gallery_image_views_user_profile_gallery_image",
                        column: x => x.image_id,
                        principalTable: "user_profile_gallery_images",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_syncshell_community_gallery_image_views_group_gid",
                table: "syncshell_community_gallery_image_views",
                column: "group_gid");

            migrationBuilder.CreateIndex(
                name: "ix_syncshell_community_gallery_image_views_user_uid",
                table: "syncshell_community_gallery_image_views",
                column: "user_uid");

            migrationBuilder.CreateIndex(
                name: "ix_user_profile_gallery_image_views_viewer_uid",
                table: "user_profile_gallery_image_views",
                column: "viewer_uid");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "syncshell_community_gallery_image_views");

            migrationBuilder.DropTable(
                name: "user_profile_gallery_image_views");

            migrationBuilder.DropColumn(
                name: "view_count",
                table: "user_profile_gallery_images");

            migrationBuilder.DropColumn(
                name: "view_count",
                table: "syncshell_community_gallery");
        }
    }
}
