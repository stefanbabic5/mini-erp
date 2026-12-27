using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class DueDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Invoices posted before had no payment terms, so they were due on their posting date (BR-20).
            migrationBuilder.AddColumn<DateOnly>(
                name: "due_date",
                schema: "invoicing",
                table: "posted_invoices",
                type: "date",
                nullable: true);

            migrationBuilder.Sql("UPDATE invoicing.posted_invoices SET due_date = posting_date;");

            migrationBuilder.AlterColumn<DateOnly>(
                name: "due_date",
                schema: "invoicing",
                table: "posted_invoices",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "payment_terms_code",
                schema: "invoicing",
                table: "posted_invoices",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "due_date",
                schema: "invoicing",
                table: "posted_invoices");

            migrationBuilder.DropColumn(
                name: "payment_terms_code",
                schema: "invoicing",
                table: "posted_invoices");
        }
    }
}
