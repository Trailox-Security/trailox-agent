namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// Every statement the agent runs on a PostgreSQL server. Each reads catalogs or statistics only: no size function (it
/// locks the table for the length of the call), no reset, and the statement text of <c>pg_stat_statements</c> only once a
/// day. The session runs with <c>statement_timeout</c> 30 s, <c>lock_timeout</c> 1 s and read-only transactions.
/// </summary>
public static class PgSql
{
    /// <summary>Connection options sent at start-up: the bounds hold even where the role sets none.</summary>
    public const string SessionOptions =
        "-c statement_timeout=30000 -c lock_timeout=1000 -c idle_in_transaction_session_timeout=60000 -c default_transaction_read_only=on";

    public const string ServerVersion = "SELECT current_setting('server_version_num')::int, current_setting('server_version')";

    /// <summary>The role the agent signs in as, and the two predefined roles its reads need.</summary>
    public const string OwnRole = """
        SELECT r.rolsuper, r.rolconnlimit,
               pg_has_role(current_user, 'pg_read_all_stats', 'USAGE') AS read_all_stats,
               pg_has_role(current_user, 'pg_read_all_settings', 'USAGE') AS read_all_settings
        FROM pg_roles r WHERE r.rolname = current_user
        """;

    /// <summary>The settings the probe checks and <c>catalog_settings</c> ships. A setting this server does not have is not a row.</summary>
    /// <remarks>
    /// 🔴 <c>pgaadauth.enable_group_sync</c> BY ITS NAME, NEVER <c>pgaadauth.%</c>. Azure's Microsoft Entra extension also
    ///    has settings that hold the server's tenant id and Azure's own endpoints.
    /// </remarks>
    public const string Settings = """
        SELECT name, setting FROM pg_settings
        WHERE name IN ('log_connections', 'log_disconnections', 'log_statement', 'log_line_prefix', 'log_destination',
                       'logging_collector', 'log_directory', 'log_filename', 'log_rotation_age', 'log_rotation_size',
                       'log_file_mode', 'log_timezone', 'log_error_verbosity', 'lc_messages', 'shared_preload_libraries', 'ssl',
                       'password_encryption', 'pg_stat_statements.max', 'pg_stat_statements.track',
                       'server_version_num', 'rds.log_retention_period', 'rds.force_ssl', 'pgaadauth.enable_group_sync')
           OR name LIKE 'pgaudit.%'
        ORDER BY name
        """;

    /// <summary>Whether <c>pg_stat_statements</c> is created in the database the agent signs in to.</summary>
    public const string StatStatementsVersion = "SELECT extversion FROM pg_extension WHERE extname = 'pg_stat_statements'";

    /// <summary>
    /// Whether the server is Azure Database for PostgreSQL flexible server: Azure's own library, loaded at start-up,
    /// defines the setting <c>azure.extensions</c> (the extensions its users may create).
    /// </summary>
    /// <remarks>
    /// ⚠ NEVER A PLACEHOLDER. Any name with a dot takes a value from SET or ALTER ROLE/DATABASE ... SET on any server.
    ///   PostgreSQL 17 lists no such placeholder in pg_settings, and the context keeps one out wherever a server would
    ///   list it (a placeholder's is <c>user</c>; Azure's own setting's is <c>sighup</c>), so only a setting the server
    ///   itself defines says Azure. Azure reserves the prefix: SET azure.anything fails there.
    /// </remarks>
    public const string AzureMarker =
        "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_settings WHERE name = 'azure.extensions' AND context <> 'user')";

    /// <summary>
    /// Aurora PostgreSQL's version, e.g. <c>17.11.1</c>: the function answers on Aurora only, and elsewhere fails with
    /// "function does not exist" (42883).
    /// </summary>
    /// <remarks>
    /// ⚠ CALL IT, DO NOT LOOK IT UP. Aurora PostgreSQL 17.11 answers <c>aurora_version()</c> but lists no function of that
    ///   name in <c>pg_proc</c> (measured as the master user and as the monitoring role), so a catalog lookup
    ///   reported every Aurora source as RDS.
    /// </remarks>
    public const string AuroraVersion = "SELECT aurora_version()";

    /// <summary>
    /// Whether <c>pg_proc</c> lists a function of an Aurora name. Aurora's own are listed nowhere, so a listed one was
    /// created in the database, and the agent calls neither (<see cref="AuroraVersion"/>, <see cref="AuroraReplicas"/>).
    /// </summary>
    /// <remarks>
    /// 🔴 NEVER RUN A PLANTED AURORA FUNCTION. Neither is in <c>pg_catalog</c>, which PostgreSQL searches first, so the call
    ///    goes through search_path: a user who may create in <c>public</c> (every user before PostgreSQL 15) could put a
    ///    function of the same name there, and the monitoring role would run it, with pg_read_all_stats. Aurora 17.11 lists
    ///    no <c>aurora%</c> function in <c>pg_proc</c>, so a listed one is never Aurora's. A
    ///    schema-qualified call is no fix: Aurora's functions are in no schema the catalog names. The check reads
    ///    <c>pg_catalog.pg_proc</c> by its full name: a search_path that names <c>pg_catalog</c> after another schema
    ///    (ALTER DATABASE ... SET) would otherwise let a <c>pg_proc</c> there answer it. It is the second line: the calls
    ///    themselves run behind <see cref="PinSearchPath"/>, since a function can be created between the check and the call.
    /// </remarks>
    public const string AuroraFunctionListed =
        "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_proc WHERE proname IN ('aurora_version', 'aurora_replica_status'))";

    /// <summary>
    /// Run first in the transaction of each Aurora call: until it ends, a name resolves in <c>pg_catalog</c> only, so a
    /// function created in any other schema, at any moment, cannot answer <see cref="AuroraVersion"/> or
    /// <see cref="AuroraReplicas"/>. LOCAL: the session's own search_path is back when the transaction ends.
    /// </summary>
    /// <remarks>
    /// ⚠ Aurora PostgreSQL 17.11 answers its functions with this search_path, although they are listed in no schema. If
    ///   it did not, Aurora would read as RDS again, not as a planted function.
    /// </remarks>
    public const string PinSearchPath = "SET LOCAL search_path = pg_catalog";

    /// <summary>Replicas that stream from this server. Aurora's readers do not stream and show here as none.</summary>
    public const string StreamingReplicas = "SELECT count(*) FROM pg_stat_replication";

    /// <summary>
    /// The name of each connection that streams from this server: on Azure (1.25.0) the agent counts the
    /// read replicas among them by Azure's own name for one (<see cref="PgProbeChecks.AzureReadReplicaPrefix"/>), and
    /// not the high-availability standby's (<see cref="PgProbeChecks.AzureReplicas"/>).
    /// </summary>
    public const string StreamingConnections = "SELECT coalesce(application_name, '') FROM pg_stat_replication";

    public const string AuroraReplicas = "SELECT count(*) - 1 FROM aurora_replica_status()";

    /// <summary>
    /// The counters of every statement shape, without their text (<c>showtext := false</c> reads no text file), for
    /// extension 1.9 and later (PostgreSQL 14+). The extension holds its lock only while it copies the entries; the joins
    /// run after.
    /// </summary>
    /// <remarks>
    /// ⚠ BY THE EXTENSION'S VERSION, NOT THE SERVER'S (<see cref="PgCatalog.SnapshotSql"/>): a major upgrade keeps the
    ///   extension's old version until <c>ALTER EXTENSION pg_stat_statements UPDATE</c>, and its old columns with it.
    /// $1 and $2 are the platform's own roles and databases (<see cref="PgPlatform"/>), whose statements are left out.
    /// </remarks>
    public const string Snapshot = $"""
        SELECT s.userid::bigint AS userid, coalesce(r.rolname, '') AS user_name, s.dbid::bigint AS dbid,
               coalesce(d.datname, '') AS database, s.queryid, s.toplevel, s.calls, s.rows, s.total_exec_time,
               s.shared_blks_hit, s.shared_blks_read, s.temp_blks_written, i.dealloc, i.stats_reset
        FROM pg_stat_statements(showtext := false) s
        LEFT JOIN pg_roles r ON r.oid = s.userid
        LEFT JOIN pg_database d ON d.oid = s.dbid
        CROSS JOIN pg_stat_statements_info i
        {NotPlatformOwn}
        """;

    /// <summary>Extension 1.8 (PostgreSQL 13): no <c>toplevel</c> column and no <c>pg_stat_statements_info</c> view.</summary>
    public const string SnapshotWithoutInfo = $"""
        SELECT s.userid::bigint AS userid, coalesce(r.rolname, '') AS user_name, s.dbid::bigint AS dbid,
               coalesce(d.datname, '') AS database, s.queryid, NULL::boolean AS toplevel, s.calls, s.rows, s.total_exec_time,
               s.shared_blks_hit, s.shared_blks_read, s.temp_blks_written, NULL::bigint AS dealloc, NULL::timestamptz AS stats_reset
        FROM pg_stat_statements(showtext := false) s
        LEFT JOIN pg_roles r ON r.oid = s.userid
        LEFT JOIN pg_database d ON d.oid = s.dbid
        {NotPlatformOwn}
        """;

    /// <summary>Extension 1.3 to 1.7, never updated since an older server: <c>total_time</c>, not yet <c>total_exec_time</c>.</summary>
    public const string SnapshotTotalTime = $"""
        SELECT s.userid::bigint AS userid, coalesce(r.rolname, '') AS user_name, s.dbid::bigint AS dbid,
               coalesce(d.datname, '') AS database, s.queryid, NULL::boolean AS toplevel, s.calls, s.rows, s.total_time AS total_exec_time,
               s.shared_blks_hit, s.shared_blks_read, s.temp_blks_written, NULL::bigint AS dealloc, NULL::timestamptz AS stats_reset
        FROM pg_stat_statements(showtext := false) s
        LEFT JOIN pg_roles r ON r.oid = s.userid
        LEFT JOIN pg_database d ON d.oid = s.dbid
        {NotPlatformOwn}
        """;

    // A role or database that is gone has no name, and is kept.
    private const string NotPlatformOwn = "WHERE coalesce(r.rolname, '') <> ALL($1::text[]) AND coalesce(d.datname, '') <> ALL($2::text[])";

    /// <summary>
    /// The statement text, once a day, cut to 4,096 characters, and whether it was cut; the agent ships the text's shape
    /// only (<see cref="PgStatementShape"/>). The platform's own roles and databases ($1, $2) are left out, as in
    /// <see cref="Snapshot"/>.
    /// </summary>
    public const string StatementText = """
        SELECT queryid, left(query, 4096) AS query, length(query) > 4096 AS cut FROM pg_stat_statements(showtext := true)
        WHERE queryid IS NOT NULL
          AND userid NOT IN (SELECT oid FROM pg_roles WHERE rolname = ANY($1::text[]))
          AND dbid NOT IN (SELECT oid FROM pg_database WHERE datname = ANY($2::text[]))
        """;

    /// <summary>
    /// <c>pg_table_stats</c> (1.29.0): the counters of each table of the database the connection is in, as the server's
    /// statistics hold them, and the table's size. No row of the table is read: <c>pg_stat_user_tables</c> shows every
    /// table's counters to <c>pg_read_all_stats</c>, whatever the role may read. At most $1 tables, by their oid, so a list
    /// cut at its limit leaves out the same tables each time.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>idx_tup_read</c> is summed over the table's indexes. An index-only scan reads rows through the index alone
    ///   and leaves <c>seq_tup_read</c> and <c>idx_tup_fetch</c> as they were: only <c>idx_tup_read</c> counts it.</item>
    /// <item>A partition names the root of its partition tree (<c>pg_partition_root</c>), and from PostgreSQL 14 the
    ///   partitioned table itself is a row that names itself, with counters of 0: its reads are counted on its
    ///   partitions. A table in no partition tree names none (<c>''</c>).</item>
    /// <item><c>stats_reset</c> is the database's (<c>pg_stat_database</c>): resetting one table's counters moves it too,
    ///   and PostgreSQL keeps no reset time per table. Null when the counters were never reset.</item>
    /// <item>A materialized view is a row of its own; a view has none (its reads are counted on its tables). A temporary
    ///   table belongs to one session and is left out.</item>
    /// </list>
    /// Measured on PostgreSQL 13 to 18 as a role with <c>pg_read_all_stats</c> and no grant on the tables.
    /// </remarks>
    public const string TableStats = """
        SELECT s.relid::bigint AS relid, s.schemaname::text AS schema_name, s.relname::text AS table_name,
               c.relkind::text AS kind, coalesce(rn.nspname::text, '') AS root_schema, coalesce(rc.relname::text, '') AS root_table,
               coalesce(s.seq_scan, 0) AS seq_scan, coalesce(s.seq_tup_read, 0) AS seq_tup_read,
               coalesce(s.idx_scan, 0) AS idx_scan, coalesce(s.idx_tup_fetch, 0) AS idx_tup_fetch,
               coalesce(i.idx_tup_read, 0) AS idx_tup_read,
               coalesce(s.n_tup_ins, 0) AS n_tup_ins, coalesce(s.n_tup_upd, 0) AS n_tup_upd, coalesce(s.n_tup_del, 0) AS n_tup_del,
               coalesce(s.n_live_tup, 0) AS n_live_tup, c.reltuples::bigint AS row_estimate, d.stats_reset
        FROM pg_stat_user_tables s
        JOIN pg_class c ON c.oid = s.relid
        LEFT JOIN (SELECT x.relid, sum(x.idx_tup_read)::bigint AS idx_tup_read FROM pg_stat_user_indexes x GROUP BY x.relid) i
               ON i.relid = s.relid
        LEFT JOIN pg_class rc ON rc.oid = pg_partition_root(s.relid)
        LEFT JOIN pg_namespace rn ON rn.oid = rc.relnamespace
        LEFT JOIN pg_stat_database d ON d.datname = current_database()
        WHERE s.schemaname::text NOT LIKE 'pg\_temp\_%'
        ORDER BY s.relid
        LIMIT $1
        """;

    /// <summary>The tables <see cref="TableStats"/> reads per database, each time.</summary>
    public const int MaxTableStatsPerDatabase = 20_000;

    /// <summary>
    /// The databases the catalog visits, less the platform's own ($1, <see cref="PgPlatform.Databases"/>): RDS's
    /// <c>rdsadmin</c>, which takes no connection, and on Azure <c>azure_sys</c> and <c>azure_maintenance</c>.
    /// </summary>
    public const string Databases = """
        SELECT datname FROM pg_database
        WHERE datallowconn AND NOT datistemplate AND datname <> ALL($1::text[])
        ORDER BY datname
        """;

    private const string UserRelations = """
        c.relkind IN ('r', 'p', 'v', 'm', 'f')
        AND n.nspname NOT IN ('pg_catalog', 'information_schema')
        AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp%'
        """;

    /// <summary>Tables and views, with their size from the planner's statistics (<c>relpages</c>), never from a size function.</summary>
    public const string Tables = $"""
        SELECT n.nspname AS schema_name, c.relname AS table_name, c.relkind::text AS kind, c.reltuples::bigint AS row_estimate,
               c.relpages::bigint * current_setting('block_size')::bigint AS approx_bytes, pg_get_userbyid(c.relowner) AS owner
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE {UserRelations}
        ORDER BY n.nspname, c.relname
        LIMIT $1
        """;

    /// <summary>The relations whose columns are read, in pages of <see cref="ColumnPageTables"/> tables.</summary>
    public const string RelationIds = $"""
        SELECT c.oid::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE {UserRelations}
        ORDER BY c.oid
        LIMIT $1
        """;

    /// <summary>One page of columns: the columns of up to 1,000 tables, so no statement holds the server long.</summary>
    public const string Columns = """
        SELECT n.nspname AS schema_name, c.relname AS table_name, a.attnum::int AS position, a.attname AS column_name,
               format_type(a.atttypid, a.atttypmod) AS data_type
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE a.attrelid = ANY($1::oid[]) AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY a.attrelid, a.attnum
        """;

    public const int ColumnPageTables = 1000;

    private const string RoleColumns = """
        r.rolname AS role_name, r.rolsuper, r.rolcreaterole, r.rolcreatedb, r.rolcanlogin, r.rolreplication,
               r.rolbypassrls, r.rolconnlimit, r.rolvaliduntil,
               coalesce((SELECT string_agg(DISTINCT b.rolname, ',' ORDER BY b.rolname)
                         FROM pg_auth_members m JOIN pg_roles b ON b.oid = m.roleid WHERE m.member = r.oid), '') AS member_of
        """;

    /// <summary>The options of a role's memberships (<see cref="MembershipOptions"/>), in the form of <c>member_of</c>.</summary>
    private const string MembershipOptionColumns = """
        coalesce(o.admin_of, '') AS admin_of, coalesce(o.noinherit_of, '') AS noinherit_of,
               coalesce(o.noset_of, '') AS noset_of
        """;

    /// <summary>
    /// The options of each membership a role holds, as three lists of role names in the form of <c>member_of</c> (sorted,
    /// comma-separated, <c>''</c> for none): <c>admin_of</c>, the roles it holds WITH ADMIN OPTION (it can grant them to
    /// others); <c>noinherit_of</c>, the roles it holds without INHERIT (their privileges do not pass to it);
    /// <c>noset_of</c>, the roles it holds without SET (it cannot SET ROLE to them).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>From 16 a membership can be granted once per grantor, each with its own options. A role is in a list only when
    ///   no grant of it says otherwise: ADMIN when any grant has it, INHERIT or SET missing when no grant has it.</item>
    /// <item>🔴 ONE TEXT FOR EVERY VERSION. <c>inherit_option</c> and <c>set_option</c> exist from 16 only, so they are read
    ///   from <c>to_jsonb(m)</c>, where a column the server does not have is null, never as columns. Before 16 a
    ///   membership's INHERIT is the member's own <c>rolinherit</c>, and SET is always allowed.</item>
    /// <item>From 16 a role made by a CREATEROLE role is granted to its maker WITH ADMIN OPTION and, unless
    ///   <c>createrole_self_grant</c> says otherwise, without INHERIT or SET: such a role is in all three lists.</item>
    /// </list>
    /// </remarks>
    private const string MembershipOptions = """
        LEFT JOIN LATERAL (
            SELECT string_agg(b.rolname, ',' ORDER BY b.rolname) FILTER (WHERE x.adm) AS admin_of,
                   string_agg(b.rolname, ',' ORDER BY b.rolname) FILTER (WHERE NOT x.inh) AS noinherit_of,
                   string_agg(b.rolname, ',' ORDER BY b.rolname) FILTER (WHERE NOT x.sets) AS noset_of
            FROM (SELECT m.roleid, bool_or(m.admin_option) AS adm,
                         bool_or(coalesce((to_jsonb(m) ->> 'inherit_option')::boolean, r.rolinherit)) AS inh,
                         bool_or(coalesce((to_jsonb(m) ->> 'set_option')::boolean, true)) AS sets
                  FROM pg_auth_members m
                  WHERE m.member = r.oid
                  GROUP BY m.roleid) x
            JOIN pg_roles b ON b.oid = x.roleid
        ) o ON true
        """;

    /// <summary>
    /// Roles, and the roles each one is a member of, less the platform's own ($1, <see cref="PgPlatform.Users"/>: Azure's
    /// <c>azuresu</c>). Roles belong to the server, not to a database. From 16 a membership can be granted once per
    /// grantor, so the names are distinct. Each role also carries what Azure's Microsoft Entra label says of it
    /// (<see cref="EntraLabel"/>); a role with no such label, as on every other server, gets <c>''</c> and false. Last come
    /// the options of its memberships (<see cref="MembershipOptions"/>).
    /// </summary>
    public const string Users = $$"""
        SELECT {{RoleColumns}},
               CASE WHEN e.tokens IS NULL THEN ''
                    WHEN 'type=user' = ANY(e.tokens) THEN 'user'
                    WHEN 'type=service' = ANY(e.tokens) THEN 'service'
                    WHEN 'type=group' = ANY(e.tokens) THEN 'group'
                    ELSE 'unknown' END AS entra_type,
               {{EntraObjectId}} AS entra_object_id,
               coalesce('admin' = ANY(e.tokens), false) AS entra_admin,
               coalesce('mfa' = ANY(e.tokens), false) AS entra_mfa,
               coalesce('extensionmanaged' = ANY(e.tokens), false) AS entra_synced,
               {{MembershipOptionColumns}}
        FROM pg_roles r
        {{EntraLabel}}
        {{MembershipOptions}}
        WHERE r.rolname <> ALL($1::text[])
        ORDER BY r.rolname
        """;

    /// <summary>The object id in a role's label (<see cref="EntraLabel"/>), in lower case, when it is a GUID; '' otherwise.</summary>
    private const string EntraObjectId = """
        coalesce((SELECT lower(substr(t, 5)) FROM unnest(e.tokens) t
                  WHERE t ~ '^oid=[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$' LIMIT 1), '')
        """;

    /// <summary>
    /// The roles Azure labels as Microsoft Entra groups, with their object ids, less the platform's own ($1): the groups
    /// whose members <c>catalog_entra_group_members</c> reads from Microsoft Graph. At most $2 rows.
    /// </summary>
    public const string EntraGroups = $$"""
        SELECT r.rolname AS role_name, {{EntraObjectId}} AS object_id
        FROM pg_roles r
        {{EntraLabel}}
        WHERE 'type=group' = ANY(e.tokens) AND r.rolname <> ALL($1::text[])
        ORDER BY r.rolname
        LIMIT $2
        """;

    /// <summary>
    /// <see cref="Users"/> on a server that keeps <c>pg_shseclabel</c> from its roles (SELECT revoked from PUBLIC): the same
    /// rows and columns, with no Microsoft Entra label read.
    /// </summary>
    public const string UsersWithoutLabels = $"""
        SELECT {RoleColumns},
               '' AS entra_type, '' AS entra_object_id, false AS entra_admin, false AS entra_mfa, false AS entra_synced,
               {MembershipOptionColumns}
        FROM pg_roles r
        {MembershipOptions}
        WHERE r.rolname <> ALL($1::text[])
        ORDER BY r.rolname
        """;

    /// <summary>
    /// The Microsoft Entra label Azure keeps on a role (extension <c>pgaadauth</c>), as its parts: provider
    /// <c>pgaadauth-int</c>, else <c>pgaadauth</c> where the role has none of the first, e.g.
    /// <c>type=user,oid=...,tenant_id=...,admin</c>. Null for a role with no label.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>🔴 BY THE ROLE'S OID, NEVER BY ITS NAME. <c>pg_seclabels.objname</c> is the name quoted as an identifier
    ///   (a name such as <c>user@domain</c> in double quotes), so the label is matched on <c>objoid</c> and on the class
    ///   of roles, <c>pg_authid</c>: <c>pg_shseclabel</c> also holds the labels of databases and tablespaces.</item>
    /// <item>🔴 ONLY THE TYPE, THE OBJECT ID AND THREE FLAGS LEAVE THE SERVER. The label also holds the tenant id, which
    ///   is never selected; the object id is shipped only when it is a GUID.</item>
    /// <item><c>pgaadauth-int</c> holds the type, the object id and the flags of every Entra role (it is what Azure's own
    ///   <c>pgaadauth_list_principals</c> reads); <c>pgaadauth</c> may not (a group mapped by its name has <c>aadauth</c>
    ///   alone there), so it is read only for a role the first does not label.</item>
    /// <item><c>pg_shseclabel</c> is readable by every role on PostgreSQL, so no grant is needed. A server with no
    ///   pgaadauth has no such label, and every role reads as not Entra.</item>
    /// </list>
    /// </remarks>
    private const string EntraLabel = """
        LEFT JOIN LATERAL (
            SELECT ARRAY(SELECT btrim(t) FROM unnest(string_to_array(l.label, ',')) t) AS tokens
            FROM pg_catalog.pg_shseclabel l
            WHERE l.objoid = r.oid AND l.classoid = 'pg_catalog.pg_authid'::regclass
              AND l.provider IN ('pgaadauth-int', 'pgaadauth')
            ORDER BY l.provider = 'pgaadauth-int' DESC
            LIMIT 1
        ) e ON true
        """;

    // aclexplode's grantee 0 is PUBLIC, which regrole would print as '-'.
    private const string Grantee = "CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE a.grantee::regrole::text END";

    /// <summary>
    /// Privileges granted on relations, schemas and the database itself, one row per grantor; <c>is_grantable</c> is true
    /// for a privilege given WITH GRANT OPTION. An owner's own grant options are implicit and never stored, so its entries
    /// read false although it can grant.
    /// </summary>
    public const string Grants = $"""
        SELECT 'table' AS object_kind, n.nspname AS schema_name, c.relname AS object_name,
               {Grantee} AS grantee, a.privilege_type, a.is_grantable
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace, LATERAL aclexplode(c.relacl) a
        WHERE c.relacl IS NOT NULL AND {UserRelations}
        UNION ALL
        SELECT 'schema', n.nspname, n.nspname, {Grantee}, a.privilege_type, a.is_grantable
        FROM pg_namespace n, LATERAL aclexplode(n.nspacl) a
        WHERE n.nspacl IS NOT NULL AND n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp%'
        UNION ALL
        SELECT 'database', '', d.datname, {Grantee}, a.privilege_type, a.is_grantable
        FROM pg_database d, LATERAL aclexplode(d.datacl) a
        WHERE d.datacl IS NOT NULL AND d.datname = current_database()
        LIMIT $1
        """;

    /// <summary>
    /// The limits of one day's catalog. A per-database list that returns as many rows as its limit is taken as cut (one
    /// more row cannot be told from none), and the stream ends with its <c>truncated</c> row.
    /// </summary>
    public const int MaxDatabases = 500;
    public const int MaxTablesPerDatabase = 50_000;
    public const int MaxGrantsPerDatabase = 200_000;
    public const int MaxColumnsPerSweep = 1_000_000;
}
