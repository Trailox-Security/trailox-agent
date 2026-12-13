using System.Text.Json;
using System.Text.Json.Serialization;

namespace Trailox.Agent.Protocol;

/// <summary>
/// The wire contract with the Trailox gateway, protocol v1. Prose in docs/PROTOCOL.md.
/// Every property is optional on the wire: the gateway may send more than this build knows,
/// and this build must keep working against a gateway that sends less.
/// </summary>
public static class ProtocolInfo
{
    public const int Version = 1;
    public const string ProtocolHeader = "X-Trailox-Protocol";
    public const string AgentVersionHeader = "X-Trailox-Agent";
    public const string RowsHeader = "X-Trailox-Rows";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static class Streams
    {
        public const string Events = "events";
        public const string Sessions = "sessions";
        public const string CatalogTables = "catalog_tables";
        public const string CatalogUsers = "catalog_users";
        public const string CatalogGrants = "catalog_grants";

        // ClickHouse (agent 1.7): the user settings that make a user read-only, so Trailox can tell which
        // users a readonly setting stops from writing.
        public const string CatalogSettings = "catalog_settings";

        // ClickHouse (agent 1.17), Redshift and Snowflake (agent 1.18): the roles each user and each role holds (on
        // Redshift also each user's groups), so Trailox can follow a user's privileges through its roles.
        public const string CatalogRoleGrants = "catalog_role_grants";

        // Redshift (agent 1.18): the grants that reach tables beyond svv_relation_privileges - system privileges on
        // every table, permissions on every table of a schema or a database, and table and view owners.
        public const string CatalogOtherGrants = "catalog_other_grants";

        // ClickHouse (agent 1.17): every grant as SHOW GRANTS prints it, so Trailox can tell a wildcard grant
        // (ON db*.*) from an exact one.
        public const string CatalogShowGrants = "catalog_show_grants";

        // Databricks (agent 1.1): statements and lineage are joined on the Trailox side; the
        // catalog is four information_schema views, one stream each.
        public const string LineageTables = "lineage_tables";
        public const string LineageColumns = "lineage_columns";
        public const string CatalogColumns = "catalog_columns";
        public const string CatalogTablePrivileges = "catalog_table_privileges";
        public const string CatalogSchemaPrivileges = "catalog_schema_privileges";

        // Databricks (agent 1.6): the workspace's service principal directory, so that an
        // automated identity shows by its name rather than its application id.
        public const string CatalogServicePrincipals = "catalog_service_principals";

        // Databricks (agent 1.20): who reaches each table through a group - the workspace's directory, its groups'
        // members, and, where the directory hides them, Unity Catalog's effective permissions - sent as answered. The
        // catalog privileges and the owners ride on catalog_other_grants.
        public const string CatalogDirectory = "catalog_directory";

        // Databricks (agent 1.27): work on all-purpose and job clusters, which writes no query history - the audit log's
        // commands, credentials and Predictive Optimization rows, and the lineage rows with no statement, each sent as
        // recorded.
        public const string ClusterAudit = "cluster_audit";
        public const string ClusterLineageTables = "cluster_lineage_tables";
        public const string ClusterLineageColumns = "cluster_lineage_columns";

        // Redshift (agent 1.2): text sequences, plan steps and unloads are joined on the Trailox side.
        public const string QueryText = "query_text";
        public const string QueryDetail = "query_detail";
        public const string Unloads = "unloads";

        // Snowflake (agent 1.3): ACCESS_HISTORY is joined to the statements and LOGIN_HISTORY to
        // the sessions on the Trailox side.
        public const string AccessHistory = "access_history";
        public const string Logins = "logins";

        // MongoDB Atlas (agent 1.8): per-minute aggregates built from Atlas log files, Atlas project events,
        // and three catalog snapshots read from the Atlas Admin API.
        public const string MongoOps = "mongo_ops";
        public const string MongoSlowOps = "mongo_slow_ops";
        public const string MongoConnections = "mongo_connections";
        public const string MongoSigninFailures = "mongo_signin_failures";
        public const string AtlasEvents = "atlas_events";
        public const string CatalogRoles = "catalog_roles";
        public const string CatalogAccessList = "catalog_access_list";

        // MongoDB Atlas (agent 1.9): the collection catalog. Each primary's database sizes from the Admin API, for
        // every source; and, only with the optional catalog user, each collection's size from the cluster itself.
        public const string CatalogDatabases = "catalog_databases";
        public const string CatalogCollections = "catalog_collections";

        // Snowflake (agent 1.11): every credential the account knows - programmatic access tokens, key pairs, MFA
        // methods and workload identities - by name, owner, status and dates. Never a secret: the view holds none.
        public const string CatalogCredentials = "catalog_credentials";

        // PostgreSQL (agent 1.12): the server log's sign-ins, failed sign-ins and DDL; pg_stat_statements counters every
        // 15 minutes at most; and the statement texts of those counters, daily.
        public const string PgLog = "pg_log";
        public const string PgStatSnapshot = "pg_stat_snapshot";
        public const string CatalogStatementText = "catalog_statement_text";

        // PostgreSQL (agent 1.29): each table's read counters (pg_stat_user_tables, and pg_stat_user_indexes summed per
        // table), from every server and every database, when the task runs. Counters only, never a row.
        public const string PgTableStats = "pg_table_stats";

        // PostgreSQL on Azure (agent 1.24, opt-in with options.entra_group_members: graph): the members of the Microsoft
        // Entra groups the server maps, from Microsoft Graph, daily.
        public const string CatalogEntraGroupMembers = "catalog_entra_group_members";

        // Oracle (agent 1.16): one record of the unified audit trail per row, read once a poll; sign-ins and statements
        // both come from it.
        public const string OraAudit = "ora_audit";
    }
}

public sealed class CheckinRequest
{
    public string AgentVersion { get; set; } = "";
    public string Host { get; set; } = "";
    public DateTime? StartedAtUtc { get; set; }
    public string ConfigFingerprint { get; set; } = "";
    public List<EndpointReport> Endpoints { get; set; } = new();
    public List<ErrorReport> LastErrors { get; set; } = new();
}

public sealed class EndpointReport
{
    public string Alias { get; set; } = "";
    public string Engine { get; set; } = "clickhouse";
    public string Kind { get; set; } = "onprem";
    public string ClusterName { get; set; } = "";
    public string MonitorUser { get; set; } = "";
    public bool CollectSessionLog { get; set; } = true;
    public bool StoreRawQueryText { get; set; } = true;
    public List<string> ExcludedDatabases { get; set; } = new();
    public EndpointCaps Caps { get; set; } = new();
    public string? ProbeError { get; set; }

    /// <summary>agent.yaml's pollMinutes, or null - then not sent. Trailox uses it when it first registers the source. (1.4.0)</summary>
    public int? PollMinutes { get; set; }

    /// <summary>agent.yaml's backfillDays, or null - then not sent. The same rule as <see cref="PollMinutes"/>. (1.4.0)</summary>
    public int? BackfillDays { get; set; }
}

public sealed class EndpointCaps
{
    public string Version { get; set; } = "";
    public List<string> Columns { get; set; } = new();
    public bool HasSessionLog { get; set; }
    public long EarliestEventMicros { get; set; }
    public long EarliestSessionMicros { get; set; }

    /// <summary>
    /// Databricks only (agent 1.27): the oldest audit row the cluster stream uses (a notebook or job command, a table or
    /// volume credential), in epoch micros; 0 when there is none or the audit log is not read. Not sent when 0, so no other
    /// engine's caps carry it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long EarliestClusterMicros { get; set; }

    /// <summary>
    /// ClickHouse only (agent 1.16): when system.query_log was created, in epoch micros; 0 when unknown. A newer value than
    /// before means the server replaced its log. Not sent when 0, so no other engine's caps carry it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long QueryLogCreatedMicros { get; set; }

    /// <summary>
    /// ClickHouse only (agent 1.16): when the newest copy of the log the server moved aside (query_log_N) was attached, in
    /// epoch micros; 0 when the monitoring user can see none. From then on the agent's windows read the copies too.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long MovedLogAttachedMicros { get; set; }

    /// <summary>
    /// Whether the source shows this agent statement TEXT. Databricks masks it unless the
    /// principal is in databricks_pii_access; ClickHouse always shows it. Trailox stores no
    /// text and no shapes when this is false.
    /// </summary>
    public bool TextReadable { get; set; } = true;

    /// <summary>MongoDB Atlas only (agent 1.8): what the probe found in the project. Null, and not sent, for every other engine.</summary>
    public AtlasCaps? Atlas { get; set; }

    /// <summary>PostgreSQL only (agent 1.12): what the probe found. Null, and not sent, for every other engine.</summary>
    public PostgresCaps? Postgres { get; set; }

    /// <summary>Oracle only (agent 1.16): what the probe found. Null, and not sent, for every other engine.</summary>
    public OracleCaps? Oracle { get; set; }
}

/// <summary>What the probe of a PostgreSQL source found. Every field is bounded by the gateway.</summary>
public sealed class PostgresCaps
{
    /// <summary>rds, aurora, azure (Azure Database for PostgreSQL flexible server) or self_managed.</summary>
    public string Platform { get; set; } = "";

    /// <summary>rds_api or file: where the agent reads the server log.</summary>
    public string LogSource { get; set; } = "";

    /// <summary>stderr, csvlog or jsonlog: the format of the log files the agent reads.</summary>
    public string LogFormat { get; set; } = "";

    /// <summary>server_version_num, e.g. 170011.</summary>
    public int ServerVersionNum { get; set; }

    /// <summary>Whether pg_stat_statements is created in the database the agent signs in to.</summary>
    public bool StatStatements { get; set; }

    /// <summary>
    /// options.entra_group_members is graph (agent 1.24): the agent reads catalog_entra_group_members, the members of the
    /// server's Microsoft Entra groups, from Microsoft Graph.
    /// </summary>
    public bool EntraGroupMembers { get; set; }

    /// <summary>The servers whose logs the agent reads: the primary first, then its replicas.</summary>
    public List<PostgresInstance> Instances { get; set; } = new();

    /// <summary>The probe's checks, as the source page shows them.</summary>
    public List<PostgresCheck> Checks { get; set; } = new();
}

public sealed class PostgresInstance
{
    /// <summary>The RDS instance identifier, or for a log directory the source's host.</summary>
    public string Id { get; set; } = "";

    /// <summary>primary or replica.</summary>
    public string Role { get; set; } = "";

    /// <summary>The start of the oldest log file there, in microseconds; 0 when unknown.</summary>
    public long OldestLogMicros { get; set; }

    /// <summary>How many minutes one log file covers (10, 60, 1440...); 0 when unknown.</summary>
    public int LogFileMinutes { get; set; }
}

public sealed class PostgresCheck
{
    public string Name { get; set; } = "";

    /// <summary>ok, warn or fail.</summary>
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>What the probe of an Oracle source found. Every field is bounded by the gateway.</summary>
public sealed class OracleCaps
{
    /// <summary>rds or self_managed.</summary>
    public string Platform { get; set; } = "";

    /// <summary>The product line, e.g. Oracle Database 19c Standard Edition 2 Release 19.0.0.0.0 - Production.</summary>
    public string Product { get; set; } = "";

    /// <summary>Enterprise, Standard Edition 2, Free...: read from <see cref="Product"/>; empty when it names none.</summary>
    public string Edition { get; set; } = "";

    /// <summary>The container the agent signs in to: a PDB's name, or a non-CDB's.</summary>
    public string Container { get; set; } = "";

    /// <summary>The server's role, as it gives it: PRIMARY, PHYSICAL STANDBY, LOGICAL STANDBY or SNAPSHOT STANDBY; null when it cannot be read.</summary>
    public string? DatabaseRole { get; set; }

    /// <summary>The user the server knows the agent as, in the server's own case.</summary>
    public string OwnUser { get; set; } = "";

    /// <summary>The program name the server records for the agent's sessions, as the server gives it.</summary>
    public string OwnProgram { get; set; } = "";

    /// <summary>When this probe read the server, in microseconds.</summary>
    public long ProbedAtMicros { get; set; }

    /// <summary>pure or mixed; empty when V$OPTION cannot be read.</summary>
    public string UnifiedMode { get; set; } = "";

    /// <summary>The AUDIT_TRAIL parameter.</summary>
    public string AuditTrail { get; set; } = "";

    /// <summary>Whether the trail's table is partitioned; null when it cannot be read.</summary>
    public bool? TrailPartitioned { get; set; }

    /// <summary>The trail's partition interval as the dictionary gives it, e.g. NUMTODSINTERVAL(1, 'DAY').</summary>
    public string TrailInterval { get; set; } = "";

    /// <summary>The trail's rows from the optimizer's statistics, never a count; null when it has none.</summary>
    public long? TrailRows { get; set; }

    /// <summary>The trail's blocks from the same statistics.</summary>
    public long? TrailBlocks { get; set; }

    /// <summary>The partition that holds today's records; empty until the day's first record opens it.</summary>
    public string TodayPartition { get; set; } = "";

    /// <summary>The end of that partition, in microseconds; 0 when unknown.</summary>
    public long TodayPartitionEndMicros { get; set; }

    /// <summary>The tablespace today's records go to.</summary>
    public string TodayTablespace { get; set; } = "";

    /// <summary>The tablespace new partitions go to, as DBMS_AUDIT_MGMT holds it.</summary>
    public string ConfiguredTablespace { get; set; } = "";

    /// <summary>What that tablespace can still take, counting its maximum; null when it cannot be read.</summary>
    public long? RoomBytes { get; set; }

    /// <summary>Its growth projected to a day, from this agent's probes of the last 24 hours; null until two are an hour apart.</summary>
    public long? GrowthBytesPerDay { get; set; }

    /// <summary>Whether a record sits in a spillover file; null when the view cannot be read.</summary>
    public bool? Spilled { get; set; }

    /// <summary>Whether the audit view has the SOURCE column (19.21 and later), which the poll then reads.</summary>
    public bool SourceColumn { get; set; }

    /// <summary>logs_only, partial, selective or full: which of the TRAILOX_* policies are enabled; empty when they cannot be read.</summary>
    public string ObservedLevel { get; set; } = "";

    /// <summary>Whether the enabled policies were read. An empty <see cref="Policies"/> alone could be a missing grant.</summary>
    public bool PoliciesRead { get; set; }

    /// <summary>The TRAILOX_* policies that are enabled, one row for each user or role.</summary>
    public List<OraclePolicy> Policies { get; set; } = new();

    /// <summary>Whether the policies' objects were read, as <see cref="PoliciesRead"/>.</summary>
    public bool PolicyObjectsRead { get; set; }

    /// <summary>The objects the TRAILOX_* policies name.</summary>
    public List<OraclePolicyObject> PolicyObjects { get; set; } = new();

    /// <summary>The probe's checks, as the source page shows them.</summary>
    public List<OracleCheck> Checks { get; set; } = new();
}

/// <summary>One row of AUDIT_UNIFIED_ENABLED_POLICIES.</summary>
public sealed class OraclePolicy
{
    public string Name { get; set; } = "";
    public string EnabledOption { get; set; } = "";
    public string EntityName { get; set; } = "";
    public string EntityType { get; set; } = "";

    /// <summary>YES or NO.</summary>
    public string Success { get; set; } = "";

    /// <summary>YES or NO.</summary>
    public string Failure { get; set; } = "";
}

/// <summary>One row of AUDIT_UNIFIED_POLICIES that names an object.</summary>
public sealed class OraclePolicyObject
{
    public string Policy { get; set; } = "";
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class OracleCheck
{
    public string Name { get; set; } = "";

    /// <summary>ok, warn or fail. A failed check refuses the source: the probe's error says so too.</summary>
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>What the probe of a MongoDB Atlas cluster found. Every field is bounded by the gateway.</summary>
public sealed class AtlasCaps
{
    public string ProjectId { get; set; } = "";
    public string ClusterName { get; set; } = "";

    /// <summary>The instance size, e.g. M10; M0 and Flex are refused by the probe.</summary>
    public string Tier { get; set; } = "";

    /// <summary>REPLICASET or SHARDED (clusterType).</summary>
    public string Topology { get; set; } = "";

    /// <summary>atlas_api or s3: where the agent reads the log files.</summary>
    public string LogSource { get; set; } = "";

    /// <summary>The processes whose logs the agent reads: the replica set members, or a sharded cluster's mongos.</summary>
    public List<AtlasProcess> Processes { get; set; } = new();

    /// <summary>The probe's checks, as the source page shows them.</summary>
    public List<AtlasCheck> Checks { get; set; } = new();
}

public sealed class AtlasProcess
{
    /// <summary>The host as the logs endpoint takes it (userAlias), e.g. cluster0-shard-00-02.abcde.mongodb.net.</summary>
    public string Host { get; set; } = "";

    /// <summary>typeName: REPLICA_PRIMARY, REPLICA_SECONDARY, SHARD_MONGOS...</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// The process's id in the Admin API (/processes <c>id</c>, <c>hostname:port</c> in the internal alias form), which
    /// its database measurements are read under (1.9.0). The agent's own: not sent to Trailox.
    /// </summary>
    [JsonIgnore]
    public string Id { get; set; } = "";

    /// <summary>
    /// When Atlas created the process (/processes <c>created</c>), if it says. The agent's own: not sent to Trailox.
    /// </summary>
    [JsonIgnore]
    public DateTime? CreatedUtc { get; set; }
}

public sealed class AtlasCheck
{
    public string Name { get; set; } = "";

    /// <summary>
    /// ok, warn or fail. The first warn is the catalog check's (1.9.0): a catalog user that holds more than it needs.
    /// </summary>
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class ErrorReport
{
    public string Alias { get; set; } = "";
    public DateTime? At { get; set; }
    public string Message { get; set; } = "";
}

public sealed class CheckinResponse
{
    public int ProtocolVersion { get; set; } = ProtocolInfo.Version;
    public string MinAgentVersion { get; set; } = "0.0.0";
    public int CheckinSeconds { get; set; } = 60;
    public List<EndpointAssignment> Endpoints { get; set; } = new();
    public List<AgentTask> Tasks { get; set; } = new();
}

public sealed class EndpointAssignment
{
    public string Alias { get; set; } = "";
    public int? EndpointId { get; set; }
    public bool Enabled { get; set; }
    public string State { get; set; } = "";
    public string? Message { get; set; }
}

public sealed class AgentTask
{
    public string ChunkId { get; set; } = "";
    public int EndpointId { get; set; }
    public string Stream { get; set; } = "";
    public long StartMicros { get; set; }
    public long EndMicros { get; set; }

    /// <summary>The limit on each call of this task's read, when Trailox sets one (agent 1.16: Oracle's audit poll).</summary>
    public int? ReadLimitSeconds { get; set; }

    /// <summary>
    /// Greater than 0: the rows may go in parts, each at most this many bytes before compression (agent 1.16). Otherwise one upload.
    /// </summary>
    public long? PartBytes { get; set; }

    /// <summary>With <see cref="PartBytes"/>: how long one part may last. Otherwise <see cref="DefaultPartSeconds"/>.</summary>
    public int? PartSeconds { get; set; }

    public const int DefaultPartSeconds = 600;

    /// <summary>Filled by the engine as it reads, for the task's report. The agent's own: not part of the task as sent.</summary>
    [JsonIgnore]
    public ReadTime ReadTime { get; } = new();
}

/// <summary>What one task's read has spent waiting on its database, with no upload time in it (agent 1.16).</summary>
public sealed class ReadTime
{
    private long _ticks;

    public void Add(TimeSpan wait) => Interlocked.Add(ref _ticks, wait.Ticks);

    /// <summary>Whole milliseconds, at least 1 once anything was counted; null for an engine that does not measure.</summary>
    public long? Millis => Interlocked.Read(ref _ticks) is > 0 and var ticks ? Math.Max(1, ticks / TimeSpan.TicksPerMillisecond) : null;
}

public sealed class ChunkAccepted
{
    public long RowsAccepted { get; set; }
    public long WatermarkMicros { get; set; }
}

/// <summary>Ends a read sent in parts: how many there were, and how long it waited on the database (agent 1.16).</summary>
public sealed class ChunkComplete
{
    public int Parts { get; set; }

    /// <summary>See <see cref="ReadTime"/>. Null, and not sent, for an engine that does not measure.</summary>
    public long? ReadMillis { get; set; }
}

public sealed class ChunkFailed
{
    /// <summary>The source has not published the whole window yet; Trailox plans it again later (agent 1.8).</summary>
    public const string NotYetPublished = "not_yet_published";

    /// <summary>The database stopped the read at its time limit; Trailox asks for shorter windows (agent 1.15).</summary>
    public const string WindowTooLong = "window_too_long";

    /// <summary>A bound on the database's side or the agent's stopped the read; Trailox asks for shorter windows (agent 1.16).</summary>
    public const string TooLargeAtSource = "too_large_at_source";

    public string Message { get; set; } = "";

    /// <summary>
    /// Why, when the agent knows: <see cref="NotYetPublished"/>, <see cref="WindowTooLong"/> or <see cref="TooLargeAtSource"/>.
    /// Null, and not sent, otherwise.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>See <see cref="ReadTime"/>, up to where the read stopped. Null, and not sent, for an engine that does not measure.</summary>
    public long? ReadMillis { get; set; }
}

public sealed class GatewayError
{
    public string Error { get; set; } = "";
    public string Message { get; set; } = "";
}
