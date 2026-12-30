using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class CreditMemosAtSef : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_e_invoice_attempts_e_invoice_submissions_invoice_id",
                schema: "invoicing",
                table: "e_invoice_attempts");

            migrationBuilder.DropPrimaryKey(
                name: "pk_e_invoice_submissions",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropIndex(
                name: "ix_e_invoice_submissions_tenant_id_status_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.RenameColumn(
                name: "invoice_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                newName: "submission_id");

            migrationBuilder.RenameIndex(
                name: "ix_e_invoice_attempts_invoice_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                newName: "ix_e_invoice_attempts_submission_id");

            migrationBuilder.AddColumn<Guid>(
                name: "id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "credit_memo_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "credit_memo_no",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "character varying(35)",
                maxLength: 35,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "kind",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "settled_at",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "settled_by",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            // Every submission so far is one of an invoice, whose id was the key. The defaults were only for the existing rows. Written by hand.
            migrationBuilder.Sql("UPDATE invoicing.e_invoice_submissions SET id = invoice_id, kind = 'Invoice';");
            migrationBuilder.Sql("ALTER TABLE invoicing.e_invoice_submissions ALTER COLUMN id DROP DEFAULT, ALTER COLUMN kind DROP DEFAULT;");

            migrationBuilder.AddPrimaryKey(
                name: "pk_e_invoice_submissions",
                schema: "invoicing",
                table: "e_invoice_submissions",
                column: "id");

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_submissions_credit_memo_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                column: "credit_memo_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_submissions_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                column: "invoice_id");

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_submissions_tenant_id_status_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                columns: new[] { "tenant_id", "status", "id" });

            migrationBuilder.AddForeignKey(
                name: "fk_e_invoice_attempts_e_invoice_submissions_submission_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                column: "submission_id",
                principalSchema: "invoicing",
                principalTable: "e_invoice_submissions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_e_invoice_submissions_posted_credit_memos_credit_memo_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                column: "credit_memo_id",
                principalSchema: "invoicing",
                principalTable: "posted_credit_memos",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_e_invoice_attempts_e_invoice_submissions_submission_id",
                schema: "invoicing",
                table: "e_invoice_attempts");

            migrationBuilder.DropForeignKey(
                name: "fk_e_invoice_submissions_posted_credit_memos_credit_memo_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropPrimaryKey(
                name: "pk_e_invoice_submissions",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropIndex(
                name: "ix_e_invoice_submissions_credit_memo_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropIndex(
                name: "ix_e_invoice_submissions_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropIndex(
                name: "ix_e_invoice_submissions_tenant_id_status_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "credit_memo_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "credit_memo_no",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "kind",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "settled_at",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "settled_by",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.RenameColumn(
                name: "submission_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                newName: "invoice_id");

            migrationBuilder.RenameIndex(
                name: "ix_e_invoice_attempts_submission_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                newName: "ix_e_invoice_attempts_invoice_id");

            migrationBuilder.AddPrimaryKey(
                name: "pk_e_invoice_submissions",
                schema: "invoicing",
                table: "e_invoice_submissions",
                column: "invoice_id");

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_submissions_tenant_id_status_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                columns: new[] { "tenant_id", "status", "invoice_id" });

            migrationBuilder.AddForeignKey(
                name: "fk_e_invoice_attempts_e_invoice_submissions_invoice_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                column: "invoice_id",
                principalSchema: "invoicing",
                principalTable: "e_invoice_submissions",
                principalColumn: "invoice_id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
