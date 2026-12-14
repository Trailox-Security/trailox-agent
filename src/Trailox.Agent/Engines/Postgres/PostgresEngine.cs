using System.Text.RegularExpressions;
using Trailox.Agent.Config;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// PostgreSQL 13 and later (agent 1.12): Amazon RDS and Aurora, read through the RDS API, Azure Database for PostgreSQL
/// flexible server, read through Azure's server log download or Log Analytics, and self-managed servers, read from their
/// log directory.
/// The agent reads the server log for sign-ins, failed sign-ins and DDL, and signs in to the server for
/// <c>pg_stat_statements</c> counters and the catalog.
/// </summary>
/// <remarks>
/// agent.yaml for this engine: <c>host</c>/<c>port</c> = the primary's address, <c>username</c> = the monitoring role,
/// and its password reference. <c>options</c>:
/// <list type="bullet">
/// <item><c>log_source</c>: <c>rds_api</c>, <c>azure_files</c>, <c>azure_log_analytics</c>, <c>azure_storage</c>,
///   <c>azure_event_hub</c> or <c>file</c>;</item>
/// <item><c>rds_api</c>: <c>instances</c> (the instance identifiers, primary first, each <c>id</c> or <c>id=host</c>)
///   and <c>rds_region</c>; the agent's own AWS identity reads the log files;</item>
/// <item><c>azure_files</c>: <c>azure_subscription</c>, <c>azure_resource_group</c> and <c>azure_server</c>; the
///   agent's own Azure identity lists the log files (<see cref="ArmAzureLogFiles"/>); with either Azure source,
///   <c>instances</c> (1.25.0) lists the primary and then its read replicas, each read as the primary is
///   (<see cref="AzureInstances"/>);</item>
/// <item><c>azure_log_analytics</c>: the same three, and optionally <c>azure_workspace_id</c> (query the workspace, not
///   the server) and <c>azure_log_table</c> (<c>PGSQLServerLogs</c> or <c>AzureDiagnostics</c>; default: the one the
///   server's rows are in); the agent's own Azure identity queries them (<see cref="ArmLogAnalyticsQuery"/>);</item>
/// <item><c>azure_storage</c> (1.30.0): the same three, and <c>azure_storage_account</c> (the storage account a diagnostic
///   setting sends the server's <c>PostgreSQLLogs</c> to) and optionally <c>azure_storage_container</c> (default
///   <c>insights-logs-postgresqllogs</c>); the agent's own Azure identity reads the blobs (<see cref="ArmAzureStorageLogs"/>);</item>
/// <item><c>azure_event_hub</c> (1.31.0): the same three, <c>azure_event_hub_namespace</c> and
///   <c>azure_event_hub_consumer_group</c> (a group of the agent's own), and optionally <c>azure_event_hub</c> (default
///   <c>insights-logs-postgresqllogs</c>), <c>azure_event_hub_transport</c> (<c>amqp</c>, the default, or <c>websockets</c>)
///   and <c>azure_event_hub_read_kb_per_second</c>; the agent's own Azure identity reads the events
///   (<see cref="AmqpAzureEventHub"/>);</item>
/// <item><c>azure_sign_in</c> (1.23.0), with any Azure source: <c>entra</c> signs in with a Microsoft Entra token of the
///   agent's Azure identity instead of a password (<see cref="PgEntraToken"/>); <c>password</c>, the default, does not;</item>
/// <item><c>file</c>: <c>log_directory</c>, the server's log directory mounted read-only in the agent's container;</item>
/// <item><c>database</c>: where the agent signs in for the counters (default <c>postgres</c>).</item>
/// </list>
/// </remarks>
public sealed class PostgresEngine : IEngine
{
    public const string LogSourceRdsApi = "rds_api";
    public const string LogSourceFile = "file";
    public const string LogSourceAzureFiles = "azure_files";
    public const string LogSourceAzureLogAnalytics = "azure_log_analytics";
    public const string LogSourceAzureStorage = "azure_storage";
    public const string LogSourceAzureEventHub = "azure_event_hub";
    public const string DefaultDatabase = "postgres";

    /// <summary><c>options.azure_sign_in</c>: the role's password (the default), or the agent's Microsoft Entra identity (1.23.0).</summary>
    public const string SignInPassword = "password";
    public const string SignInEntra = "entra";

    /// <summary>The end of every Azure Database for PostgreSQL flexible server's own name in Azure's public cloud.</summary>
    public const string AzureHostSuffix = ".postgres.database.azure.com";

    private static readonly HashSet<string> KnownOptions = new(StringComparer.Ordinal)
    {
        "log_source", "instances", "rds_region", "log_directory", "database", "azure_subscription", "azure_resource_group", "azure_server",
        "azure_workspace_id", "azure_log_table", "azure_sign_in", "entra_group_members", "azure_storage_account", "azure_storage_container",
        "azure_event_hub_namespace", "azure_event_hub", "azure_event_hub_consumer_group", "azure_event_hub_transport",
        "azure_event_hub_read_kb_per_second",
    };

    private static readonly string[] AzureOptions = { "azure_subscription", "azure_resource_group", "azure_server" };
    private static readonly string[] LogAnalyticsOptions = { "azure_workspace_id", "azure_log_table" };
    private static readonly string[] StorageOptions = { "azure_storage_account", "azure_storage_container" };
    private static readonly string[] EventHubOptions =
    {
        "azure_event_hub_namespace", "azure_event_hub", "azure_event_hub_consumer_group", "azure_event_hub_transport",
        "azure_event_hub_read_kb_per_second",
    };
    private const string AzureSources = LogSourceAzureFiles + ", " + LogSourceAzureLogAnalytics + ", " + LogSourceAzureStorage + " or "
        + LogSourceAzureEventHub;

    /// <summary><c>options.azure_event_hub_transport</c>: AMQP on 5671 (the default), or AMQP over WebSockets on 443.</summary>
    public const string TransportAmqp = "amqp";
    public const string TransportWebSockets = "websockets";

    /// <summary>Whether a log source reads an Azure Database for PostgreSQL flexible server's log through Azure.</summary>
    public static bool IsAzureSource(string? source) =>
        source is LogSourceAzureFiles or LogSourceAzureLogAnalytics or LogSourceAzureStorage or LogSourceAzureEventHub;

    // Azure: a subscription is a GUID; a resource group is 1-90 letters, digits, '-', '_', '.', '(' and ')', not ending in
    // '.'; a flexible server's name is 3-63 lower-case letters, digits and '-', neither first nor last.
    private static readonly Regex SubscriptionPattern = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", RegexOptions.Compiled);
    private static readonly Regex ResourceGroupPattern = new(@"^[-\w.()]{0,89}[-\w()]\z", RegexOptions.Compiled);
    private static readonly Regex AzureServerPattern = new(@"^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.Compiled);

    // A storage account's name is 3-24 lower-case letters and digits; a container's 3-63 lower-case letters, digits and
    // '-', a letter or digit first and last, no two '-' together.
    private static readonly Regex StorageAccountPattern = new(@"^[a-z0-9]{3,24}\z", RegexOptions.Compiled);
    private static readonly Regex ContainerPattern = new(@"^(?!.*--)[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.Compiled);

    // RDS instance identifiers: a letter, then letters, digits and '-', at most 63.
    private static readonly Regex InstancePattern = new(@"^[A-Za-z][A-Za-z0-9-]{0,62}\z", RegexOptions.Compiled);
    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9.\-:\[\]]{1,253}\z", RegexOptions.Compiled);
    private static readonly Regex RegionPattern = new(@"^[a-z]{2,4}(-[a-z]+)+-[0-9]+\z", RegexOptions.Compiled);
    private static readonly Regex RolePattern = new(@"^[A-Za-z0-9_.@\-]{1,63}\z", RegexOptions.Compiled);
    private static readonly Regex DatabasePattern = new(@"^[A-Za-z0-9_\-]{1,63}\z", RegexOptions.Compiled);

    // An RDS instance endpoint, <instance id>.<account hash>.<region>.rds.amazonaws.com: a replica's differs only in its first
    // label. An Aurora cluster endpoint's second label is cluster-<hash> or cluster-ro-<hash>, and does not match.
    private static readonly Regex RdsInstanceEndpoint = new(@"^(?<id>[A-Za-z][A-Za-z0-9-]{0,62})\.[a-z0-9]+\.[a-z0-9-]+\.rds\.amazonaws\.com(\.cn)?\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public string Name => "postgres";

    public IReadOnlyList<string> Validate(EndpointConfig e)
    {
        var problems = new List<string>();
        e.Host = e.Host.Trim();
        e.Username = e.Username.Trim();
        if (e.Port == 0)
        {
            e.Port = 5432;
        }
        if (!HostPattern.IsMatch(e.Host))
        {
            problems.Add("host: the primary's address, e.g. orders.abc123.eu-west-1.rds.amazonaws.com or 127.0.0.1");
        }
        if (e.Port is < 1 or > 65535)
        {
            problems.Add("port: 1-65535 (PostgreSQL listens on 5432 by default)");
        }
        if (!RolePattern.IsMatch(e.Username))
        {
            problems.Add("username: the monitoring role the setup script created, e.g. trailox_monitor");
        }
        foreach (var key in e.Options.Keys.Where(k => !KnownOptions.Contains(k)))
        {
            // Secrets go through password_env/password_file only, never through options.
            problems.Add($"options.{key}: not an option of the postgres engine (known: {string.Join(", ", KnownOptions)})");
        }
        foreach (var key in e.Options.Keys.ToList())
        {
            e.Options[key] = e.Options[key].Trim();
        }
        if (e.Options.TryGetValue("database", out var database) && !DatabasePattern.IsMatch(database))
        {
            problems.Add("options.database: the database the agent signs in to for pg_stat_statements, e.g. postgres");
        }

        var source = e.Options.GetValueOrDefault("log_source", "");
        if (source == LogSourceRdsApi)
        {
            e.Kind = "cloud";
            ValidateRds(e, problems);
        }
        else if (source == LogSourceAzureFiles)
        {
            e.Kind = "cloud";
            OnlyWith(e, LogAnalyticsOptions, LogSourceAzureLogAnalytics, problems);
            OnlyWith(e, StorageOptions, LogSourceAzureStorage, problems);
            OnlyWith(e, EventHubOptions, LogSourceAzureEventHub, problems);
            ValidateAzure(e, problems);
        }
        else if (source == LogSourceAzureLogAnalytics)
        {
            e.Kind = "cloud";
            OnlyWith(e, StorageOptions, LogSourceAzureStorage, problems);
            OnlyWith(e, EventHubOptions, LogSourceAzureEventHub, problems);
            ValidateAzure(e, problems);
            ValidateLogAnalytics(e, problems);
        }
        else if (source == LogSourceAzureStorage)
        {
            e.Kind = "cloud";
            OnlyWith(e, LogAnalyticsOptions, LogSourceAzureLogAnalytics, problems);
            OnlyWith(e, EventHubOptions, LogSourceAzureEventHub, problems);
            ValidateAzure(e, problems);
            ValidateStorage(e, problems);
        }
        else if (source == LogSourceAzureEventHub)
        {
            e.Kind = "cloud";
            OnlyWith(e, LogAnalyticsOptions, LogSourceAzureLogAnalytics, problems);
            OnlyWith(e, StorageOptions, LogSourceAzureStorage, problems);
            ValidateAzure(e, problems);
            ValidateEventHub(e, problems);
        }
        else if (source == LogSourceFile)
        {
            ValidateFile(e, problems);
        }
        else
        {
            problems.Add($"options.log_source: {LogSourceRdsApi} (Amazon RDS and Aurora), {LogSourceAzureFiles}, "
                + $"{LogSourceAzureLogAnalytics}, {LogSourceAzureStorage} or {LogSourceAzureEventHub} (Azure Database for PostgreSQL "
                + "flexible server: its server log download, its rows in Log Analytics, its blobs in a storage account, or its events in "
                + $"an event hub) or {LogSourceFile} (a self-managed server's log directory)");
        }
        ValidateSignIn(e, source, problems);
        ValidateGroupMembers(e, source, problems);
        return problems;
    }

    public const string GroupMembersGraph = "graph";
    public const string GroupMembersOff = "off";

    /// <summary>
    /// Whether the agent reads the members of the server's Microsoft Entra groups from Microsoft Graph
    /// (<c>options.entra_group_members: graph</c>).
    /// </summary>
    public static bool GraphGroupMembers(EndpointConfig e) =>
        e.Options.TryGetValue("entra_group_members", out var members) && members.Trim() == GroupMembersGraph;

    /// <summary>
    /// <c>options.entra_group_members</c>: off unless asked for. Graph is read as the agent's Azure identity, the one an
    /// Azure log source signs in with.
    /// </summary>
    private static void ValidateGroupMembers(EndpointConfig e, string source, List<string> problems)
    {
        if (!e.Options.TryGetValue("entra_group_members", out var members))
        {
            return;
        }
        if (members is not (GroupMembersGraph or GroupMembersOff))
        {
            problems.Add($"options.entra_group_members: {GroupMembersGraph} (read the members of the server's Microsoft Entra groups from "
                + $"Microsoft Graph) or {GroupMembersOff} (the default)");
            return;
        }
        if (members == GroupMembersGraph && !IsAzureSource(source))
        {
            problems.Add($"options.entra_group_members: {GroupMembersGraph} only with log_source: {AzureSources} (Azure Database for "
                + "PostgreSQL flexible server, read as the agent's Azure identity)");
        }
    }

    /// <summary>Whether the endpoint signs in with the agent's Microsoft Entra identity (<c>options.azure_sign_in: entra</c>).</summary>
    public static bool EntraSignIn(EndpointConfig e) => e.Options.TryGetValue("azure_sign_in", out var signIn) && signIn.Trim() == SignInEntra;

    /// <summary>With Entra sign-in there is no password: the agent's identity signs in with a token.</summary>
    public string? SignsInWithout(EndpointConfig e) => EntraSignIn(e)
        ? "with options.azure_sign_in: entra: the agent signs in with a Microsoft Entra token of its Azure identity"
        : null;

    /// <summary>
    /// <c>options.azure_sign_in</c>. Entra sign-in is Azure's, and sends a token as a clear-text password, so it needs TLS
    /// and the server's own Azure name: the agent checks the certificate against it, and sends the token to no other host.
    /// </summary>
    private static void ValidateSignIn(EndpointConfig e, string source, List<string> problems)
    {
        if (!e.Options.TryGetValue("azure_sign_in", out var signIn))
        {
            return;
        }
        if (signIn is not (SignInPassword or SignInEntra))
        {
            problems.Add($"options.azure_sign_in: {SignInEntra} (the agent's Microsoft Entra identity signs in) or {SignInPassword} (the default)");
            return;
        }
        if (signIn != SignInEntra)
        {
            return;
        }
        if (!IsAzureSource(source))
        {
            problems.Add($"options.azure_sign_in: {SignInEntra} only with log_source: {AzureSources} (Azure Database for PostgreSQL flexible server)");
        }
        if (!e.Tls)
        {
            problems.Add($"tls: true with options.azure_sign_in: {SignInEntra}: the token is sent only inside TLS, with the server's certificate checked");
        }
        if (!IsAzureName(e.Host))
        {
            problems.Add($"host: the server's own name, e.g. orders{AzureHostSuffix}, with options.azure_sign_in: {SignInEntra}: the agent "
                + "checks the server's certificate against it, and sends its token to no other host");
        }
        else if (e.Options.ContainsKey("instances") && IsAzureSource(source)
            && AzureServerPattern.IsMatch(e.Options.GetValueOrDefault("azure_server", "")))
        {
            foreach (var replica in AzureInstances(e, out _).Skip(1).Where(i => !IsAzureName(i.Host)))
            {
                problems.Add($"options.instances: {replica.Id}'s host must be its own name, e.g. {replica.Id}{AzureHostSuffix}, with "
                    + $"options.azure_sign_in: {SignInEntra}: the agent checks each server's certificate against it, and sends its token to no other host");
            }
        }
    }

    private static bool IsAzureName(string host) =>
        host.EndsWith(AzureHostSuffix, StringComparison.OrdinalIgnoreCase) && host.Length > AzureHostSuffix.Length;

    private static void OnlyWith(EndpointConfig e, IEnumerable<string> keys, string source, List<string> problems)
    {
        foreach (var key in keys.Where(e.Options.ContainsKey))
        {
            problems.Add($"options.{key}: only with log_source: {source}");
        }
    }

    private static void ValidateRds(EndpointConfig e, List<string> problems)
    {
        OnlyWith(e, new[] { "log_directory" }, LogSourceFile, problems);
        OnlyWith(e, AzureOptions, AzureSources, problems);
        OnlyWith(e, LogAnalyticsOptions, LogSourceAzureLogAnalytics, problems);
        OnlyWith(e, StorageOptions, LogSourceAzureStorage, problems);
        OnlyWith(e, EventHubOptions, LogSourceAzureEventHub, problems);
        if (!RegionPattern.IsMatch(e.Options.GetValueOrDefault("rds_region", "")))
        {
            problems.Add("options.rds_region: the instances' AWS region, e.g. eu-west-1");
        }
        var instances = Instances(e, out var instanceProblems);
        problems.AddRange(instanceProblems);
        if (instanceProblems.Count == 0 && instances.Select(i => i.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != instances.Count)
        {
            problems.Add("options.instances: an instance is listed twice");
        }
    }

    private static void ValidateAzure(EndpointConfig e, List<string> problems)
    {
        OnlyWith(e, new[] { "rds_region" }, LogSourceRdsApi, problems);
        OnlyWith(e, new[] { "log_directory" }, LogSourceFile, problems);
        if (!SubscriptionPattern.IsMatch(e.Options.GetValueOrDefault("azure_subscription", "")))
        {
            problems.Add("options.azure_subscription: the server's subscription id, e.g. 00000000-0000-0000-0000-000000000000");
        }
        if (!ResourceGroupPattern.IsMatch(e.Options.GetValueOrDefault("azure_resource_group", "")))
        {
            problems.Add("options.azure_resource_group: the server's resource group, e.g. rg-databases");
        }
        if (!AzureServerPattern.IsMatch(e.Options.GetValueOrDefault("azure_server", "")))
        {
            problems.Add("options.azure_server: the flexible server's name, the first label of its host (orders for orders.postgres.database.azure.com)");
        }
        else if (e.Options.ContainsKey("instances"))
        {
            AzureInstances(e, out var instanceProblems);
            problems.AddRange(instanceProblems);
        }
    }

    private static void ValidateLogAnalytics(EndpointConfig e, List<string> problems)
    {
        if (e.Options.TryGetValue("azure_workspace_id", out var workspace) && !SubscriptionPattern.IsMatch(workspace))
        {
            problems.Add("options.azure_workspace_id: the Log Analytics workspace's id (a GUID, its \"Workspace ID\"), e.g. "
                + "00000000-0000-0000-0000-000000000000; leave it out to query the server's own rows");
        }
        if (e.Options.TryGetValue("azure_log_table", out var table) && !AzureLogTables.All.Contains(table, StringComparer.Ordinal))
        {
            problems.Add($"options.azure_log_table: {string.Join(" or ", AzureLogTables.All)} (the diagnostic setting's destination "
                + "table: Resource specific, or Azure diagnostics); leave it out to use the one that holds the server's rows");
        }
    }

    private static void ValidateStorage(EndpointConfig e, List<string> problems)
    {
        if (!StorageAccountPattern.IsMatch(e.Options.GetValueOrDefault("azure_storage_account", "")))
        {
            problems.Add("options.azure_storage_account: the storage account's name (3-24 lower-case letters and digits) that the "
                + "server's diagnostic setting sends its PostgreSQLLogs to");
        }
        if (e.Options.TryGetValue("azure_storage_container", out var container) && !ContainerPattern.IsMatch(container))
        {
            problems.Add("options.azure_storage_container: the container's name (3-63 lower-case letters, digits and '-'); leave it "
                + $"out for {AzureStorageNames.DefaultContainer}, the one a diagnostic setting writes");
        }
    }

    private static void ValidateEventHub(EndpointConfig e, List<string> problems)
    {
        if (!AzureEventHubNames.Namespace.IsMatch(e.Options.GetValueOrDefault("azure_event_hub_namespace", "")))
        {
            problems.Add("options.azure_event_hub_namespace: the Event Hubs namespace the server's diagnostic setting streams its "
                + "PostgreSQLLogs to: its name (6-50 letters, digits and '-'), or its host, e.g. contoso-logs.servicebus.windows.net");
        }
        if (e.Options.TryGetValue("azure_event_hub", out var hub) && !AzureEventHubNames.Hub.IsMatch(hub))
        {
            problems.Add("options.azure_event_hub: the event hub's name (letters, digits, '.', '-' and '_'); leave it out for "
                + $"{AzureEventHubNames.DefaultHub}, the one a diagnostic setting makes when it names none");
        }
        if (!AzureEventHubNames.ConsumerGroup.IsMatch(e.Options.GetValueOrDefault("azure_event_hub_consumer_group", "")))
        {
            problems.Add("options.azure_event_hub_consumer_group: the consumer group made for the agent on the hub (letters, digits, "
                + "'.', '-' and '_'). The agent never guesses one: another reader's group would share its connections");
        }
        if (e.Options.TryGetValue("azure_event_hub_transport", out var transport) && transport is not (TransportAmqp or TransportWebSockets))
        {
            problems.Add($"options.azure_event_hub_transport: {TransportAmqp} (port 5671, the default) or {TransportWebSockets} (port 443)");
        }
        if (e.Options.TryGetValue("azure_event_hub_read_kb_per_second", out var rate)
            && !(int.TryParse(rate, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var kb)
                && kb is >= 64 and <= 1_048_576))
        {
            problems.Add("options.azure_event_hub_read_kb_per_second: how fast the agent reads the hub, 64-1048576 KB a second (default "
                + $"{AzureEventHubLogReader.ReadBytesPerSecond / 1024}); every reader of the hub shares its throughput units' egress");
        }
    }

    private static void ValidateFile(EndpointConfig e, List<string> problems)
    {
        OnlyWith(e, new[] { "rds_region" }, LogSourceRdsApi, problems);
        OnlyWith(e, new[] { "instances" }, $"{LogSourceRdsApi}, {AzureSources}", problems);
        OnlyWith(e, AzureOptions, AzureSources, problems);
        OnlyWith(e, LogAnalyticsOptions, LogSourceAzureLogAnalytics, problems);
        OnlyWith(e, StorageOptions, LogSourceAzureStorage, problems);
        OnlyWith(e, EventHubOptions, LogSourceAzureEventHub, problems);
        var dir = e.Options.GetValueOrDefault("log_directory", "");
        if (!dir.StartsWith('/'))
        {
            problems.Add("options.log_directory: the absolute path where the server's log directory is mounted in the agent's container, e.g. /var/log/trailox-pg");
        }
    }

    /// <summary>
    /// The instances of an <c>rds_api</c> source, primary first. A replica's host, when not given, is derived from the
    /// primary's (<see cref="ReplicaHost"/>); where it cannot be, the replica must be listed as <c>id=host</c>, and
    /// <paramref name="problems"/> says so.
    /// </summary>
    /// <param name="problems">What is wrong with <c>options.instances</c>, as Validate reports it; empty when nothing is.</param>
    public static IReadOnlyList<PgInstance> Instances(EndpointConfig e, out List<string> problems)
    {
        problems = new List<string>();
        var malformed = new List<string>();
        var list = new List<PgInstance>();
        var raw = e.Options.GetValueOrDefault("instances", "");
        foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = item.IndexOf('=');
            var id = eq < 0 ? item : item[..eq].Trim();
            var host = eq < 0 ? "" : item[(eq + 1)..].Trim();
            if (!InstancePattern.IsMatch(id) || (host.Length > 0 && !HostPattern.IsMatch(host)))
            {
                malformed.Add(item);
                continue;
            }
            if (host.Length == 0 && list.Count > 0)
            {
                if (ReplicaHost(e.Host, list[0].Id, id) is not { } derived)
                {
                    problems.Add($"options.instances: list {id} as {id}=<its host>: the host is not the RDS instance endpoint of {list[0].Id} "
                        + $"({list[0].Id}.<...>.rds.amazonaws.com), so a replica's cannot be derived from it");
                    continue;
                }
                host = derived;
            }
            list.Add(new PgInstance(id, host.Length == 0 ? e.Host : host, list.Count == 0 ? "primary" : "replica"));
        }
        if (malformed.Count > 0 || (list.Count == 0 && problems.Count == 0))
        {
            problems.Insert(0, "options.instances: the RDS instance identifiers, primary first, separated by commas, each as id or id=host "
                + (malformed.Count > 0 ? $"(not an identifier: {string.Join(", ", malformed)})" : "(none given)"));
        }
        return list;
    }

    /// <summary>
    /// The servers of an Azure source, primary first (1.25.0): <c>options.azure_server</c> alone, or with
    /// <c>options.instances</c> the primary (its <c>azure_server</c>) and then its read replicas, each <c>server</c> or
    /// <c>server=host</c>. A replica's host, when not given, is the primary's with the replica's name as its first label
    /// (<c>orders-r1.postgres.database.azure.com</c> beside <c>orders.postgres.database.azure.com</c>); where the primary's host
    /// does not begin with its name (an address), the replica must be listed as <c>server=host</c>.
    /// </summary>
    /// <remarks>
    /// An Azure read replica is a server of its own, with its own log, its own diagnostic setting and its own name; its
    /// roles and their Entra mappings are the primary's, by replication. The high-availability standby serves no client and
    /// is never listed.
    /// </remarks>
    /// <param name="problems">What is wrong with <c>options.instances</c>, as Validate reports it; empty when nothing is.</param>
    public static IReadOnlyList<PgInstance> AzureInstances(EndpointConfig e, out List<string> problems)
    {
        problems = new List<string>();
        var primary = e.Options.GetValueOrDefault("azure_server", "");
        var list = new List<PgInstance> { new(primary, e.Host, "primary") };
        if (!e.Options.TryGetValue("instances", out var raw))
        {
            return list;
        }
        var items = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0 || items[0] != primary)
        {
            problems.Add($"options.instances: the primary first, as its azure_server ({primary}), then each read replica's server name, "
                + $"separated by commas: {primary}, {primary}-replica-1");
            return list;
        }
        var malformed = new List<string>();
        foreach (var item in items.Skip(1))
        {
            var eq = item.IndexOf('=');
            var id = eq < 0 ? item : item[..eq].Trim();
            var host = eq < 0 ? "" : item[(eq + 1)..].Trim();
            if (!AzureServerPattern.IsMatch(id) || (host.Length > 0 && !HostPattern.IsMatch(host)))
            {
                malformed.Add(item);
                continue;
            }
            if (list.Any(i => i.Id == id))
            {
                problems.Add($"options.instances: {id} is listed twice");
                continue;
            }
            if (host.Length == 0)
            {
                if (AzureReplicaHost(e.Host, primary, id) is not { } derived)
                {
                    problems.Add($"options.instances: list {id} as {id}=<its host>: host does not begin with {primary}., so a replica's "
                        + "cannot be derived from it");
                    continue;
                }
                host = derived;
            }
            list.Add(new PgInstance(id, host, "replica"));
        }
        if (malformed.Count > 0)
        {
            problems.Insert(0, "options.instances: each read replica as its flexible server's name (lower-case letters, digits and '-') or "
                + $"name=host (not a server name: {string.Join(", ", malformed)})");
        }
        return list;
    }

    /// <summary>
    /// An Azure replica's host, from the primary's: the primary's with its first label, the server's name, replaced. Null
    /// when the host does not begin with the server's name (an address, or another name).
    /// </summary>
    internal static string? AzureReplicaHost(string primaryHost, string primary, string replica) =>
        primaryHost.StartsWith(primary + ".", StringComparison.OrdinalIgnoreCase) && primaryHost.Length > primary.Length + 1
            ? replica + primaryHost[primary.Length..]
            : null;

    /// <summary>
    /// A replica's host, from the primary's: only when that is the primary's own RDS instance endpoint, whose first label is
    /// the instance identifier and which differs from a replica's only there. Null for an address, a CNAME or an Aurora
    /// cluster endpoint, whose replica host cannot be guessed.
    /// </summary>
    internal static string? ReplicaHost(string primaryHost, string primaryId, string replicaId)
    {
        var m = RdsInstanceEndpoint.Match(primaryHost);
        return m.Success && string.Equals(m.Groups["id"].Value, primaryId, StringComparison.OrdinalIgnoreCase)
            ? replicaId + primaryHost[m.Groups["id"].Length..]
            : null;
    }

    public IEngineSource CreateSource(EndpointConfig endpoint, IHttpClientFactory httpClientFactory) =>
        new PgSource(endpoint, http: httpClientFactory.CreateClient(Name));
}

/// <summary>One server of a source: its RDS instance identifier (or, for a log directory, the source's host), the address the agent signs in to, and its role.</summary>
public sealed record PgInstance(string Id, string Host, string Role);
