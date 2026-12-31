using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Platform.Migrations
{
    /// <inheritdoc />
    public partial class AuditTrail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "audit_entries",
                schema: "platform",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                    origin = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: true),
                    user_name = table.Column<string>(type: "text", nullable: true),
                    database_user = table.Column<string>(type: "text", nullable: false),
                    table_name = table.Column<string>(type: "text", nullable: false),
                    row_id = table.Column<string>(type: "text", nullable: false),
                    parent_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "text", nullable: false),
                    changes = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_entries", x => new { x.tenant_id, x.id });
                });

            migrationBuilder.CreateTable(
                name: "audit_settings",
                schema: "platform",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    keep_months = table.Column<int>(type: "integer", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_settings", x => x.tenant_id);
                    table.CheckConstraint("ck_audit_settings_keep_months", "keep_months BETWEEN 6 AND 120");
                });

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_parent",
                schema: "platform",
                table: "audit_entries",
                columns: new[] { "tenant_id", "parent_id", "id" },
                filter: "parent_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_row",
                schema: "platform",
                table: "audit_entries",
                columns: new[] { "tenant_id", "table_name", "row_id", "id" });

            migrationBuilder.Sql("""
                -- Records the change of one row (BR-36, ADR-0030). Arguments of the trigger, column names separated by commas:
                --   0: the key, 1: the id of the document that the row is a line of (or empty),
                --   2: columns whose content is not recorded, 3: columns that are not recorded when the application changes them.
                -- It runs with the rights of its owner, so the application role needs none to write entries.
                CREATE FUNCTION platform.record_change() RETURNS trigger
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
                DECLARE
                    -- Set by the API on its connections (DatabaseSession). Empty: somebody else changed the row.
                    origin text := coalesce(nullif(current_setting('app.origin', true), ''), 'Database');
                    row_before jsonb := CASE WHEN TG_OP <> 'INSERT' THEN to_jsonb(OLD) END;
                    row_after jsonb := CASE WHEN TG_OP <> 'DELETE' THEN to_jsonb(NEW) END;
                    moved boolean := coalesce(row_before ->> 'tenant_id' <> row_after ->> 'tenant_id', false);
                    hidden text[] := string_to_array(TG_ARGV[2], ',');
                    ignored text[] := '{}';
                    old_row jsonb;
                    new_row jsonb;
                    any_row jsonb;
                    tenant uuid;
                    changed jsonb;
                BEGIN
                    IF origin <> 'Database' THEN
                        ignored := ARRAY['created_at', 'updated_at'] || string_to_array(TG_ARGV[3], ',');
                    END IF;

                    -- One entry. A row moved to another tenant, which only happens past the application, is two: the tenant that
                    -- loses it sees a Delete, the one that gets it an Insert, and neither sees the other.
                    FOR old_row, new_row IN
                        SELECT row_before, row_after WHERE NOT moved
                        UNION ALL SELECT row_before, NULL WHERE moved
                        UNION ALL SELECT NULL, row_after WHERE moved
                    LOOP
                        any_row := coalesce(old_row, new_row);
                        tenant := (any_row ->> 'tenant_id')::uuid;

                        -- A change of the settings is recorded also while the trail is off (BR-37).
                        CONTINUE WHEN TG_RELID <> 'platform.audit_settings'::regclass
                            AND EXISTS (SELECT FROM platform.audit_settings s WHERE s.tenant_id = tenant AND NOT s.is_enabled);

                        SELECT jsonb_object_agg(key, CASE
                            WHEN key = ANY (hidden) THEN jsonb_build_object('hidden', true)
                            ELSE jsonb_build_object('old', o.value, 'new', n.value) END)
                        INTO changed
                        FROM jsonb_each(coalesce(old_row, '{}')) o
                        FULL JOIN jsonb_each(coalesce(new_row, '{}')) n USING (key)
                        WHERE coalesce(o.value, 'null') <> coalesce(n.value, 'null')
                          AND key <> ALL (ignored)
                          AND key <> 'tenant_id'; -- the entry has it

                        CONTINUE WHEN changed IS NULL;

                        INSERT INTO platform.audit_entries
                            (tenant_id, origin, user_id, user_name, database_user, table_name, row_id, parent_id, action, changes)
                        VALUES (
                            tenant,
                            origin,
                            nullif(current_setting('app.user_id', true), ''),
                            nullif(current_setting('app.user_name', true), ''),
                            session_user,
                            TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME,
                            (SELECT string_agg(any_row ->> k.name, '/' ORDER BY k.position)
                             FROM unnest(string_to_array(TG_ARGV[0], ',')) WITH ORDINALITY AS k(name, position)),
                            (any_row ->> nullif(TG_ARGV[1], ''))::uuid,
                            CASE WHEN old_row IS NULL THEN 'Insert' WHEN new_row IS NULL THEN 'Delete' ELSE 'Update' END,
                            changed);
                    END LOOP;
                    RETURN NULL;
                END
                $function$;

                -- The only way for the application to delete entries (BR-37). Never younger than 6 months, whatever the settings say.
                -- At most so many at once, so that no statement runs into its timeout; the caller repeats it until none is left.
                CREATE FUNCTION platform.delete_old_audit_entries(at_most integer) RETURNS bigint
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
                DECLARE
                    tenant uuid := '00000000-0000-0000-0000-000000000000'; -- before every other
                    -- The id of an entry is a UUIDv7, which begins with its time, so the primary key finds the old ones of a tenant
                    -- without reading the others.
                    first_kept uuid;
                    part bigint;
                    deleted bigint := 0;
                BEGIN
                    LOOP
                        -- The next tenant, by the primary key too: reading all entries for the list of tenants would be slow.
                        SELECT e.tenant_id INTO tenant FROM platform.audit_entries e
                        WHERE e.tenant_id > tenant ORDER BY e.tenant_id LIMIT 1;
                        EXIT WHEN NOT FOUND;

                        first_kept := uuidv7(-make_interval(months => greatest(6, coalesce(
                            (SELECT s.keep_months FROM platform.audit_settings s WHERE s.tenant_id = tenant), 12))));

                        DELETE FROM platform.audit_entries
                        WHERE (tenant_id, id) IN (
                            SELECT e.tenant_id, e.id FROM platform.audit_entries e
                            WHERE e.tenant_id = tenant AND e.id < first_kept
                            ORDER BY e.id
                            LIMIT at_most - deleted);
                        GET DIAGNOSTICS part = ROW_COUNT;
                        deleted := deleted + part;
                        EXIT WHEN deleted >= at_most;
                    END LOOP;
                    RETURN deleted;
                END
                $function$;

                REVOKE EXECUTE ON FUNCTION platform.record_change(), platform.delete_old_audit_entries(integer) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION platform.delete_old_audit_entries(integer) TO mini_erp_app;

                -- ADR-0012. Entries are written by the trigger only.
                GRANT SELECT ON platform.audit_entries TO mini_erp_app;
                GRANT SELECT, INSERT, UPDATE ON platform.audit_settings TO mini_erp_app;

                -- Every change.
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON platform.company_information
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('tenant_id', '', 'logo', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON platform.bank_accounts
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON platform.number_series
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('code,year', '', '', 'last_no');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON platform.audit_settings
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('tenant_id', '', '', '');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_change ON platform.company_information;
                DROP TRIGGER record_change ON platform.bank_accounts;
                DROP TRIGGER record_change ON platform.number_series;
                DROP TRIGGER record_change ON platform.audit_settings;
                DROP FUNCTION platform.record_change();
                DROP FUNCTION platform.delete_old_audit_entries(integer);
                """);

            migrationBuilder.DropTable(
                name: "audit_entries",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "audit_settings",
                schema: "platform");
        }
    }
}
