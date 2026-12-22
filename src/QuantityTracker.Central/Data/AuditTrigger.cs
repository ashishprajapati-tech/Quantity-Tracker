namespace QuantityTracker.Central.Data;

/// <summary>SQL that makes the AuditLog table append-only (AC32). Used by the initial migration.</summary>
internal static class AuditTrigger
{
    public const string Create = """
        CREATE FUNCTION qtc_audit_log_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            RAISE EXCEPTION 'AuditLog is append-only: % is not allowed', TG_OP USING ERRCODE = 'insufficient_privilege';
        END
        $$;
        CREATE TRIGGER qtc_audit_log_no_update_delete BEFORE UPDATE OR DELETE ON "AuditLog"
            FOR EACH ROW EXECUTE FUNCTION qtc_audit_log_append_only();
        CREATE TRIGGER qtc_audit_log_no_truncate BEFORE TRUNCATE ON "AuditLog"
            FOR EACH STATEMENT EXECUTE FUNCTION qtc_audit_log_append_only();
        """;

    public const string Drop = """
        DROP TRIGGER IF EXISTS qtc_audit_log_no_truncate ON "AuditLog";
        DROP TRIGGER IF EXISTS qtc_audit_log_no_update_delete ON "AuditLog";
        DROP FUNCTION IF EXISTS qtc_audit_log_append_only();
        """;
}
