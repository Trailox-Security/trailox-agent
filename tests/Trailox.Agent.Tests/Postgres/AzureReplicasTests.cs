using System.Globalization;
using System.Text.Json;
using Trailox.Agent.Config;
using Trailox.Agent.Engines.Postgres;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// Azure read replicas in one source (1.25.0): <c>options.instances</c> with <c>azure_files</c> and
/// <c>azure_log_analytics</c>, the primary first. Each replica is a server of its own, with its own log, read as the
/// primary is, and its rows ship under its own name.
/// </summary>
public class AzureReplicasTests
{
    private static readonly DateTime Later = new(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);

    private static EndpointConfig Azure(string? instances, string source = PostgresEngine.LogSourceAzureLogAnalytics,
        string host = "orders.postgres.database.azure.com")
    {
        var e = new EndpointConfig
        {
            Alias = "orders",
            Engine = "postgres",
            Host = host,
            Port = 5432,
            Tls = true,
            Username = "trailox_monitor",
            StoreRawQueryText = true,
            Options = new Dictionary<string, string>
            {
                ["log_source"] = source,
                ["azure_subscription"] = "00000000-0000-0000-0000-000000000000",
                ["azure_resource_group"] = "rg-databases",
                ["azure_server"] = "orders",
            },
        };
        if (instances != null)
        {
            e.Options["instances"] = instances;
        }
        return e;
    }

    [Theory]
    [InlineData(PostgresEngine.LogSourceAzureLogAnalytics)]
    [InlineData(PostgresEngine.LogSourceAzureFiles)]
    public void A_replica_is_listed_after_the_primary_and_its_host_comes_from_the_primarys(string source)
    {
        var e = Azure("orders, orders-r1, orders-r2=orders-r2.privatelink.postgres.database.azure.com", source);

        Assert.Empty(new PostgresEngine().Validate(e));
        Assert.Equal(new[]
        {
            ("orders", "orders.postgres.database.azure.com", "primary"),
            ("orders-r1", "orders-r1.postgres.database.azure.com", "replica"),
            ("orders-r2", "orders-r2.privatelink.postgres.database.azure.com", "replica"),
        }, PostgresEngine.AzureInstances(e, out _).Select(i => (i.Id, i.Host, i.Role)));
    }

    [Fact]
    public void Without_instances_an_azure_source_is_its_one_server()
    {
        var e = Azure(null);

        Assert.Empty(new PostgresEngine().Validate(e));
        Assert.Equal(new[] { ("orders", "orders.postgres.database.azure.com", "primary") },
            PostgresEngine.AzureInstances(e, out _).Select(i => (i.Id, i.Host, i.Role)));
    }

    [Theory]
    [InlineData("orders-r1, orders", "the primary first, as its azure_server (orders)")]
    [InlineData("", "the primary first")]
    [InlineData("orders, Orders-R1", "not a server name: Orders-R1")]
    [InlineData("orders, orders-r1, orders-r1", "orders-r1 is listed twice")]
    [InlineData("orders, orders", "orders is listed twice")]
    public void A_wrong_list_says_what_is_wrong(string instances, string problem)
    {
        Assert.Contains(new PostgresEngine().Validate(Azure(instances)), p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Fact]
    public void A_replica_of_a_primary_named_by_its_address_names_its_own_host()
    {
        var e = Azure("orders, orders-r1", host: "10.0.0.5");

        Assert.Contains(new PostgresEngine().Validate(e), p => p.Contains("list orders-r1 as orders-r1=<its host>", StringComparison.Ordinal));
        e.Options["instances"] = "orders, orders-r1=10.0.0.6";
        Assert.Empty(new PostgresEngine().Validate(e));
    }

    [Fact]
    public void With_entra_sign_in_every_replica_is_named_by_its_azure_name()
    {
        var e = Azure("orders, orders-r1=10.0.0.6");
        e.Options["azure_sign_in"] = PostgresEngine.SignInEntra;

        Assert.Contains(new PostgresEngine().Validate(e), p => p.Contains("orders-r1's host must be its own name", StringComparison.Ordinal));
        e.Options["instances"] = "orders, orders-r1";
        Assert.Empty(new PostgresEngine().Validate(e));
    }

    [Fact]
    public void Instances_stay_refused_for_a_log_directory()
    {
        var e = new EndpointConfig
        {
            Alias = "billing",
            Engine = "postgres",
            Host = "127.0.0.1",
            Username = "trailox_monitor",
            Options = new Dictionary<string, string> { ["log_source"] = "file", ["log_directory"] = "/var/log/pg", ["instances"] = "a, b" },
        };

        Assert.Contains(new PostgresEngine().Validate(e), p => p == "options.instances: only with log_source: rds_api, azure_files or azure_log_analytics");
    }

    // ---- The replicas check: read replicas, never the high-availability standby ----

    /// <summary>
    /// pg_stat_replication on a flexible server (here: orders) with one read replica and high availability on, as measured (as
    /// the monitoring role, which sees what the admin sees): the replica, then the standby's two connections.
    /// </summary>
    private static readonly string[] WithHa =
    {
        "azure_asyncreplica_3c5e7a9b1d2f",       // sync_state async: the read replica
        "azure_standby_8b4d6f0a2c1e_standby",    // quorum, in synchronous_standby_names: the HA standby
        "orders-wxyz",                           // quorum, in synchronous_standby_names: the HA standby's second connection
    };

    [Fact]
    public void The_high_availability_standby_is_no_replica_to_list()
    {
        Assert.Equal(("ok", "1 read replica is read"), Check(WithHa, listed: 1));
        Assert.Equal(("ok", "no read replica"), Check(WithHa[1..], listed: 0));
    }

    [Fact]
    public void A_read_replica_not_listed_warns()
    {
        Assert.Equal(("warn", "1 read replica streams from the primary and 0 are listed in options.instances: the reads, sign-ins and "
            + "schema changes on 1 read replica are not read. List each after the primary (az postgres flexible-server replica list names them)"),
            Check(WithHa, listed: 0));
        var two = WithHa.Append("azure_asyncreplica_0c2b7e19d4f6").ToArray();
        Assert.StartsWith("2 read replicas stream from the primary and 1 is listed", Check(two, listed: 1).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Logical_replication_of_the_customers_own_is_not_a_read_replica()
    {
        Assert.Equal("ok", Check(new[] { "debezium_orders" }, listed: 0).Status);
    }

    private static (string Status, string Message) Check(IReadOnlyList<string> streaming, int listed)
    {
        var check = PgProbeChecks.AzureReplicas(streaming, listed);
        Assert.Equal("replicas", check.Name);
        return (check.Status, check.Message);
    }

    // ---- Reading: one log per server ----

    private static long Micros(string utc) =>
        (DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    private static string S(JsonElement row, string column) =>
        row.GetProperty(column).ValueKind == JsonValueKind.Null ? "<null>" : row.GetProperty(column).ToString();

    /// <summary>
    /// The same session id (<c>%c</c>: the process's start, 17:04:00, and pid) on both servers, as two servers can write
    /// it. Both signed in before the window, alice on the primary and bob on the replica; inside it alice runs DDL on the
    /// primary and bob reads on the replica, whose AUDIT line names no user.
    /// </summary>
    private static readonly string[] Primary =
    {
        "2026-01-15 17:04:00 UTC-69691e00.43c79-LOG:  connection received: host=192.0.2.20 port=56118",
        "2026-01-15 17:04:00 UTC-69691e00.43c79-LOG:  connection authorized: user=alice database=postgres application_name=psql SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
        "2026-01-15 17:06:30 UTC-69691e00.43c79-LOG:  statement: CREATE TABLE on_primary (x int)",
        "2026-01-15 17:12:00 UTC-6969aaaa.10000-LOG:  checkpoint starting: time",
    };

    private static readonly string[] Replica =
    {
        "2026-01-15 17:04:00 UTC-69691e00.43c79-LOG:  connection received: host=192.0.2.30 port=40100",
        "2026-01-15 17:04:00 UTC-69691e00.43c79-LOG:  connection authorized: user=bob database=postgres application_name=reports SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
        "2026-01-15 17:07:00 UTC-69691e00.43c79-LOG:  AUDIT: SESSION,1,1,READ,SELECT,,,\"SELECT holder FROM td.cards WHERE id < 10\",<not logged>",
        "2026-01-15 17:12:00 UTC-6969bbbb.20000-LOG:  restartpoint starting: time",
    };

    /// <summary>The lines as Log Analytics keeps them: one row a record, a line that continues one inside its Message.</summary>
    private static List<AzureLogRow> AsRows(IEnumerable<string> lines)
    {
        var records = new List<string>();
        foreach (var line in lines)
        {
            if (char.IsDigit(line[0]))
            {
                records.Add(line);
            }
            else
            {
                records[^1] += "\n" + line;
            }
        }
        return records.Select((record, i) => new AzureLogRow(
            DateTime.SpecifyKind(DateTime.Parse(record[..19], CultureInfo.InvariantCulture), DateTimeKind.Utc).Ticks + i,
            $"00000000-0000-1000-8000-{i:x12}", record, Array.Empty<PgAzureLine.Field>())).ToList();
    }

    private sealed class Rows : IAzureLogQuery
    {
        private readonly List<AzureLogRow> _rows;

        public Rows(List<AzureLogRow> rows) => _rows = rows;

        public int Queries { get; private set; }

        public Task<AzureLogPage> RowsAsync(AzureLogTarget target, long fromMicros, long toMicros, AzureLogPosition? after, int max, CancellationToken ct)
        {
            Queries++;
            var rows = _rows.Where(r => r.Micros >= fromMicros && r.Micros < toMicros)
                .Where(r => after is not { } p || r.Ticks > p.Ticks || (r.Ticks == p.Ticks && string.CompareOrdinal(r.ItemId, p.ItemId) > 0))
                .OrderBy(r => r.Ticks).ThenBy(r => r.ItemId, StringComparer.Ordinal).Take(max).ToList();
            return Task.FromResult(new AzureLogPage(rows, rows.Sum(r => r.Message.Length), Partial: false));
        }

        public Task<bool> AnyFromAsync(AzureLogTarget target, long micros, CancellationToken ct) => Task.FromResult(_rows.Any(r => r.Micros >= micros));

        public Task<IReadOnlyList<AzureLogTableRows>> TablesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AzureLogTableRows>>(
            _rows.Count == 0 ? Array.Empty<AzureLogTableRows>()
                : new[] { new AzureLogTableRows(AzureLogTables.ResourceSpecific, "aaaaaaaa-0000-0000-0000-000000000001", _rows.Count, _rows.Max(r => r.Micros)) });

        public Task<long?> OldestMicrosAsync(AzureLogTarget target, CancellationToken ct) =>
            Task.FromResult<long?>(_rows.Count == 0 ? null : _rows.Min(r => r.Micros));
    }

    private static async Task<List<JsonElement>> WindowAsync(PgSource source, string from, string to)
    {
        var task = new AgentTask { ChunkId = "c1", EndpointId = 1, Stream = ProtocolInfo.Streams.PgLog, StartMicros = Micros(from), EndMicros = Micros(to) };
        await using var stream = (await source.OpenAsync(task, CancellationToken.None))!;
        using var text = new StreamReader(stream.Body);
        return (await text.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    /// <summary>
    /// 🔴 A window reads each server's own rows and ships them under its name, and a line's user comes from its own
    ///    server's sign-in: the replica's DDL is bob's although the primary's session of the same id is alice's.
    /// </summary>
    [Fact]
    public async Task Each_server_ships_its_own_rows_with_its_own_sessions_users()
    {
        var logs = new Dictionary<string, Rows> { ["orders"] = new(AsRows(Primary)), ["orders-r1"] = new(AsRows(Replica)) };
        var source = new PgSource(Azure("orders, orders-r1"), utcNow: () => Later, logAnalyticsOf: s => logs[s]);

        var rows = (await WindowAsync(source, "2026-01-15 17:05:00", "2026-01-15 17:10:00")).Where(r => S(r, "level") != "summary").ToList();

        Assert.Contains(rows, r => S(r, "instance") == "orders" && S(r, "message") == "statement: CREATE TABLE on_primary (x int)" && S(r, "user") == "alice");
        var read = Assert.Single(rows, r => S(r, "instance") == "orders-r1" && S(r, "audit_class") == "READ");
        Assert.Equal(("bob", "reports"), (S(read, "user"), S(read, "application_name")));
        Assert.DoesNotContain(rows, r => S(r, "instance") == "orders-r1" && S(r, "user") == "alice");
        Assert.True(logs["orders-r1"].Queries > 0);
    }

    /// <summary>
    /// 🔴 A new replica's log begins with its primary's, line for line (measured: 652 of 652 lines): those ship once, as the
    ///    primary's. A replica's own line whose continuation reads like one of the primary's still ships whole.
    /// </summary>
    [Fact]
    public async Task A_replicas_copy_of_the_primarys_log_is_not_shipped_again()
    {
        string[] primary =
        {
            "2026-01-15 17:05:00 UTC-69691e3c.43c79-LOG:  connection received: host=192.0.2.20 port=56118",
            "2026-01-15 17:05:01 UTC-69691e3c.43c79-LOG:  connection authorized: user=alice database=postgres application_name=psql SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
            "2026-01-15 17:05:30 UTC-69691e3c.43c79-LOG:  statement: CREATE TABLE copied (x int,",
            "\ty int)",
            "2026-01-15 17:12:00 UTC-6969aaaa.10000-LOG:  checkpoint starting: time",
        };
        var replica = primary.Take(4).Concat(new[]
        {
            // The replica's own log, from when it was made.
            "2026-01-15 17:06:00 UTC-69691e78.500-LOG:  connection received: host=192.0.2.30 port=40100",
            "2026-01-15 17:06:00 UTC-69691e78.500-LOG:  connection authorized: user=bob database=postgres application_name=reports SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
            "2026-01-15 17:07:00 UTC-69691e78.500-LOG:  AUDIT: SESSION,1,1,READ,SELECT,,,\"SELECT a,",
            "\ty int)\",<not logged>",
            "2026-01-15 17:12:00 UTC-6969bbbb.20000-LOG:  restartpoint starting: time",
        });
        var logs = new Dictionary<string, Rows> { ["orders"] = new(AsRows(primary)), ["orders-r1"] = new(AsRows(replica)) };
        var source = new PgSource(Azure("orders, orders-r1"), utcNow: () => Later, logAnalyticsOf: s => logs[s]);

        var rows = (await WindowAsync(source, "2026-01-15 17:05:00", "2026-01-15 17:10:00")).Where(r => S(r, "level") != "summary").ToList();

        Assert.Single(rows, r => S(r, "message").StartsWith("statement: CREATE TABLE copied", StringComparison.Ordinal));
        Assert.Equal("orders", S(rows.Single(r => S(r, "message").StartsWith("statement: CREATE TABLE copied", StringComparison.Ordinal)), "instance"));
        Assert.DoesNotContain(rows, r => S(r, "instance") == "orders-r1" && S(r, "user") == "alice");
        var read = Assert.Single(rows, r => S(r, "instance") == "orders-r1" && S(r, "audit_class") == "READ");
        Assert.Equal("bob", S(read, "user"));
        Assert.Contains("y int)", S(read, "message"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_probe_reports_each_servers_log()
    {
        var logs = new Dictionary<string, Rows> { ["orders"] = new(AsRows(Primary)), ["orders-r1"] = new(new List<AzureLogRow>()) };
        var source = new PgSource(Azure("orders, orders-r1"), utcNow: () => Later, logAnalyticsOf: s => logs[s]);

        var (instances, checks) = await source.AzureLogReportAsync(CancellationToken.None);

        Assert.Equal(new[] { ("orders", "primary"), ("orders-r1", "replica") }, instances.Select(i => (i.Id, i.Role)));
        Assert.Equal(2, checks.Count(c => c.Name == "log_analytics"));
        Assert.Contains(checks, c => c.Name == "log_analytics" && c.Message.StartsWith("orders: ", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Name == "log_analytics" && c.Message.StartsWith("orders-r1: ", StringComparison.Ordinal));
    }
}
