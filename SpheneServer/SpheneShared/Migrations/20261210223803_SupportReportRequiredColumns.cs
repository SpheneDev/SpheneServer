using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SpheneShared.Migrations
{
    /// <inheritdoc />
    public partial class SupportReportRequiredColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ValidateRequiredColumnsArePopulated(migrationBuilder);
            AlterRequiredStringColumn(migrationBuilder, "reporter_uid", 10);
            AlterRequiredStringColumn(migrationBuilder, "reference_code", 24);
            AlterRequiredStringColumn(migrationBuilder, "payload_hash_sha256", 64);
            AlterRequiredStringColumn(migrationBuilder, "compression", 16);
            AlterRequiredStringColumn(migrationBuilder, "client_version", 32);
            migrationBuilder.AlterColumn<byte[]>(
                name: "compressed_payload",
                table: "support_reports",
                type: "bytea",
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "bytea",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            AlterNullableStringColumn(migrationBuilder, "reporter_uid", 10);
            AlterNullableStringColumn(migrationBuilder, "reference_code", 24);
            AlterNullableStringColumn(migrationBuilder, "payload_hash_sha256", 64);
            AlterNullableStringColumn(migrationBuilder, "compression", 16);
            AlterNullableStringColumn(migrationBuilder, "client_version", 32);
            migrationBuilder.AlterColumn<byte[]>(
                name: "compressed_payload",
                table: "support_reports",
                type: "bytea",
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "bytea");
        }

        private static void ValidateRequiredColumnsArePopulated(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM support_reports
                        WHERE reporter_uid IS NULL
                           OR reference_code IS NULL
                           OR payload_hash_sha256 IS NULL
                           OR compression IS NULL
                           OR compressed_payload IS NULL
                           OR client_version IS NULL
                    ) THEN
                        RAISE EXCEPTION 'support_reports contains NULL values in required columns; inspect and repair those rows before applying SupportReportRequiredColumns';
                    END IF;
                END $$;
                """);
        }

        private static void AlterRequiredStringColumn(MigrationBuilder migrationBuilder, string name, int maxLength)
        {
            migrationBuilder.AlterColumn<string>(
                name: name,
                table: "support_reports",
                type: $"character varying({maxLength})",
                maxLength: maxLength,
                nullable: false,
                oldClrType: typeof(string),
                oldType: $"character varying({maxLength})",
                oldMaxLength: maxLength,
                oldNullable: true);
        }

        private static void AlterNullableStringColumn(MigrationBuilder migrationBuilder, string name, int maxLength)
        {
            migrationBuilder.AlterColumn<string>(
                name: name,
                table: "support_reports",
                type: $"character varying({maxLength})",
                maxLength: maxLength,
                nullable: true,
                oldClrType: typeof(string),
                oldType: $"character varying({maxLength})",
                oldMaxLength: maxLength);
        }
    }
}
