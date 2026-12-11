using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class ProfileAudience : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Existing rows keep the historic opt-in meaning "everything not
            // hidden is public" - restricting to friends-only per section is
            // a deliberate owner action in the new audience editor.
            migrationBuilder.AddColumn<int>(
                name: "profile_audience",
                table: "user_profile_data",
                type: "integer",
                nullable: false,
                defaultValue: 255);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "profile_audience",
                table: "user_profile_data");
        }
    }
}
