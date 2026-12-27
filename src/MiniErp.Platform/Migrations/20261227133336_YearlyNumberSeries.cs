using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Platform.Migrations
{
    /// <inheritdoc />
    public partial class YearlyNumberSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "pk_number_series",
                schema: "platform",
                table: "number_series");

            migrationBuilder.AddColumn<int>(
                name: "year",
                schema: "platform",
                table: "number_series",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddPrimaryKey(
                name: "pk_number_series",
                schema: "platform",
                table: "number_series",
                columns: new[] { "tenant_id", "code", "year" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The old key has no year: a yearly counter would become an ordinary one and repeat its numbers.
            // The lock waits for postings that are still running, so the check sees their numbers too.
            migrationBuilder.Sql("""
                LOCK TABLE platform.number_series IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM platform.number_series WHERE year <> 0 AND last_no > 0) THEN
                        RAISE EXCEPTION 'The yearly number series have numbers, so this migration cannot be undone.';
                    END IF;
                END $$;
                DELETE FROM platform.number_series WHERE year <> 0;
                """);

            migrationBuilder.DropPrimaryKey(
                name: "pk_number_series",
                schema: "platform",
                table: "number_series");

            migrationBuilder.DropColumn(
                name: "year",
                schema: "platform",
                table: "number_series");

            migrationBuilder.AddPrimaryKey(
                name: "pk_number_series",
                schema: "platform",
                table: "number_series",
                columns: new[] { "tenant_id", "code" });
        }
    }
}
