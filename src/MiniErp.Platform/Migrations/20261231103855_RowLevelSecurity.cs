using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Platform.Migrations
{
    /// <inheritdoc />
    public partial class RowLevelSecurity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- ADR-0031. The connection says for which tenant it works (DatabaseSession). One that does not gets an error.
                -- The owner is not bound by the policies: migrations and the functions of ADR-0030 and ADR-0031 work for every tenant.
                ALTER TABLE platform.audit_entries ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.audit_entries
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE platform.audit_settings ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.audit_settings
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE platform.bank_accounts ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.bank_accounts
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE platform.company_information ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.company_information
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE platform.idempotency_records ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.idempotency_records
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE platform.number_series ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.number_series
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE platform.outbox_messages ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON platform.outbox_messages
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);

                -- The next message that is due, of any tenant: counts the attempt and hides the message until the lease ends (ADR-0019).
                -- SKIP LOCKED passes over a row that another dispatcher is claiming at this moment. The result has the row version too,
                -- which a result of the type of the table would not have.
                CREATE FUNCTION platform.claim_outbox_message(handled_types text[], due_at timestamptz, leased_until timestamptz)
                RETURNS TABLE (
                    id uuid, tenant_id uuid, type varchar, payload jsonb, occurred_at timestamptz, trace_parent varchar, attempts integer,
                    next_attempt_at timestamptz, processed_at timestamptz, failed_at timestamptz, last_error varchar, xmin xid)
                LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
                    UPDATE platform.outbox_messages AS message
                    SET attempts = message.attempts + 1, next_attempt_at = leased_until
                    WHERE message.id = (
                        SELECT due.id
                        FROM platform.outbox_messages AS due
                        WHERE due.processed_at IS NULL AND due.failed_at IS NULL AND due.next_attempt_at <= due_at AND due.type = ANY (handled_types)
                        ORDER BY due.next_attempt_at, due.id
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED)
                    RETURNING message.id, message.tenant_id, message.type, message.payload, message.occurred_at, message.trace_parent, message.attempts,
                        message.next_attempt_at, message.processed_at, message.failed_at, message.last_error, message.xmin
                $function$;

                -- The only way for the application to delete messages: processed more than 30 days ago, whatever the caller wants.
                CREATE FUNCTION platform.delete_old_outbox_messages() RETURNS void
                LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
                    DELETE FROM platform.outbox_messages WHERE processed_at < now() - interval '30 days'
                $function$;

                REVOKE EXECUTE ON FUNCTION platform.claim_outbox_message(text[], timestamptz, timestamptz), platform.delete_old_outbox_messages() FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION platform.claim_outbox_message(text[], timestamptz, timestamptz), platform.delete_old_outbox_messages() TO mini_erp_app;
                REVOKE DELETE ON platform.outbox_messages FROM mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                GRANT DELETE ON platform.outbox_messages TO mini_erp_app;
                DROP FUNCTION platform.claim_outbox_message(text[], timestamptz, timestamptz);
                DROP FUNCTION platform.delete_old_outbox_messages();
                DROP POLICY tenant_isolation ON platform.audit_entries;
                ALTER TABLE platform.audit_entries DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON platform.audit_settings;
                ALTER TABLE platform.audit_settings DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON platform.bank_accounts;
                ALTER TABLE platform.bank_accounts DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON platform.company_information;
                ALTER TABLE platform.company_information DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON platform.idempotency_records;
                ALTER TABLE platform.idempotency_records DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON platform.number_series;
                ALTER TABLE platform.number_series DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON platform.outbox_messages;
                ALTER TABLE platform.outbox_messages DISABLE ROW LEVEL SECURITY;
                """);
        }
    }
}
