using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Trailox.Agent.Config;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// <c>pg_table_stats</c> (1.29.0): each table's read counters, from every server and every database, as the server's
/// statistics hold them.
/// </summary>
public class PgTableStatsTests
{
    /// <summary>The columns of a row, in their order: the statement's, then the three the agent adds.</summary>
    private static readonly string[] Columns =
    {
        "relid", "schema_name", "table_name", "kind", "root_schema", "root_table", "seq_scan", "seq_tup_read", "idx_scan",
        "idx_tup_fetch", "idx_tup_read", "n_tup_ins", "n_tup_upd", "n_tup_del", "n_live_tup", "row_estimate", "stats_reset",
        "database", "instance", "taken_at",
    };

    private static List<JsonElement> Rows(ArrayBufferWriter<byte> buffer) =>
        Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    [Fact]
    public void The_statement_reads_the_columns_in_order_from_statistics_only()
    {
        var select = PgSql.TableStats[..PgSql.TableStats.IndexOf("FROM pg_stat_user_tables s", StringComparison.Ordinal)];
        var named = Regex.Matches(select, @"(?: AS |\bd\.)(\w+)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(Columns[..17], named);
        // Counters and PostgreSQL's row estimate only: no size function (each takes a lock), no row of a table.
        Assert.DoesNotMatch(@"pg_(total_)?relation_size|pg_table_size", PgSql.TableStats);
        Assert.Contains("FROM pg_stat_user_tables s", PgSql.TableStats);
        Assert.Contains("FROM pg_stat_user_indexes x GROUP BY x.relid", PgSql.TableStats);
        Assert.Contains("pg_partition_root(s.relid)", PgSql.TableStats);
        Assert.EndsWith("ORDER BY s.relid\nLIMIT $1", PgSql.TableStats.ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public void A_cut_list_ends_with_a_truncated_row_of_every_column()
    {
        var buffer = new ArrayBufferWriter<byte>();

        PgCatalog.TableStatsTruncated(new RowSink(buffer), "orders-replica-1", "clinic", new DateTime(2026, 12, 13, 14, 0, 0, DateTimeKind.Utc));

        var row = Assert.Single(Rows(buffer));
        Assert.Equal(Columns, row.EnumerateObject().Select(p => p.Name));
        Assert.Equal(PgCatalog.TruncatedKind, row.GetProperty("kind").GetString());
        Assert.Equal("clinic", row.GetProperty("database").GetString());
        Assert.Equal("orders-replica-1", row.GetProperty("instance").GetString());
        Assert.Equal("2026-12-13T14:00:00.000000Z", row.GetProperty("taken_at").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("stats_reset").ValueKind);
        Assert.All(Columns[6..16], c => Assert.Equal(0, row.GetProperty(c).GetInt64()));
    }

    /// <summary>
    /// 🔴 Live, when <c>TRAILOX_PG_LIVE</c> holds a connection string to a throwaway server as its superuser, over TCP with a
    ///    SCRAM password: the agent's own sign-in, as a monitoring role with <c>pg_read_all_stats</c> and no grant on the
    ///    tables, reads a database made for the test. Between two reads: a whole read of a table, an index-only read and a
    ///    read of a partitioned table. The roles and the database are made for the test and dropped after it.
    /// </summary>
    [Fact]
    public async Task Live_the_counters_of_each_read_are_read_from_every_database()
    {
        var live = Environment.GetEnvironmentVariable("TRAILOX_PG_LIVE");
        if (string.IsNullOrWhiteSpace(live))
        {
            return;
        }
        var s = Guid.NewGuid().ToString("N")[..8];
        var role = $"ts_mon_{s}";
        var database = $"ts_db_{s}";
        var password = Guid.NewGuid().ToString("N");
        var server = new NpgsqlConnectionStringBuilder(live);
        await using (var admin = new NpgsqlConnection(live))
        {
            await admin.OpenAsync();
            await Exec(admin, "SET password_encryption = 'scram-sha-256'");
            await Exec(admin, $"CREATE ROLE {role} LOGIN PASSWORD '{password}' IN ROLE pg_read_all_stats");
            await Exec(admin, $"CREATE DATABASE {database}");
        }
        try
        {
            var inDb = new NpgsqlConnectionStringBuilder(live) { Database = database }.ConnectionString;
            await using (var owner = new NpgsqlConnection(inDb))
            {
                await owner.OpenAsync();
                await Exec(owner, """
                    CREATE SCHEMA ehr;
                    CREATE TABLE ehr.patients (id int PRIMARY KEY, name text);
                    INSERT INTO ehr.patients SELECT g, 'n' || g FROM generate_series(1, 1000) g;
                    CREATE TABLE ehr.visits (id int, note text) PARTITION BY RANGE (id);
                    CREATE TABLE ehr.visits_a PARTITION OF ehr.visits FOR VALUES FROM (1) TO (501);
                    CREATE TABLE ehr.visits_b PARTITION OF ehr.visits FOR VALUES FROM (501) TO (1001);
                    INSERT INTO ehr.visits SELECT g, 'v' || g FROM generate_series(1, 1000) g;
                    """);
                await Exec(owner, "VACUUM ANALYZE");
            }
            var catalog = new PgCatalog(new EndpointConfig
            {
                Alias = "live",
                Engine = "postgres",
                Host = server.Host!,
                Port = server.Port,
                Username = role,
                Password = password,
                // The throwaway server has no TLS; the agent still signs in with SCRAM only.
                Tls = false,
                Options = new Dictionary<string, string> { ["log_source"] = "file", ["log_directory"] = "/var/log/postgresql" },
            });
            var instances = new[] { new PgInstance("live", server.Host!, "primary") };

            var before = await ReadAsync(catalog, instances);
            // Not pooled: the connection must end, so that 13 and 14 send its counters.
            await using (var reader = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(inDb) { Pooling = false }.ConnectionString))
            {
                await reader.OpenAsync();
                await Exec(reader, "SELECT count(*) FROM ehr.patients");
                await Exec(reader, "SET enable_seqscan = off; SET enable_bitmapscan = off; SELECT count(id) FROM ehr.patients WHERE id <= 300");
                await Exec(reader, "SELECT count(*) FROM ehr.visits");
            }
            // The reads' counters reach the statistics when their connection ends, on every version (13 and 14 only then).
            await Task.Delay(TimeSpan.FromSeconds(2));
            var after = await ReadAsync(catalog, instances);

            var mine = after.Where(r => r.GetProperty("database").GetString() == database).ToList();
            Assert.Equal(new[] { "patients", "visits_a", "visits_b" },
                mine.Where(r => r.GetProperty("kind").GetString() == "r").Select(r => r.GetProperty("table_name").GetString()).Order());
            Assert.All(mine, r => Assert.Equal(Columns, r.EnumerateObject().Select(p => p.Name)));
            Assert.All(mine, r => Assert.Equal("live", r.GetProperty("instance").GetString()));
            long Rise(string table, string counter) =>
                Value(after, database, table, counter) - Value(before, database, table, counter);
            Assert.Equal(1000, Rise("patients", "seq_tup_read"));
            Assert.Equal(300, Rise("patients", "idx_tup_read"));
            Assert.Equal(0, Rise("patients", "idx_tup_fetch"));
            Assert.Equal(1000, Rise("visits_a", "seq_tup_read") + Rise("visits_b", "seq_tup_read"));
            Assert.All(mine.Where(r => r.GetProperty("table_name").GetString()!.StartsWith("visits", StringComparison.Ordinal)),
                r => Assert.Equal("ehr.visits", r.GetProperty("root_schema").GetString() + "." + r.GetProperty("root_table").GetString()));
            Assert.Equal("", mine.Single(r => r.GetProperty("table_name").GetString() == "patients").GetProperty("root_table").GetString());
            // Every database the role may connect to is read, the one it signs in to as well.
            Assert.Contains(after, r => r.GetProperty("database").GetString() == "postgres" || r.GetProperty("database").GetString() == database);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(live);
            await admin.OpenAsync();
            await Exec(admin, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
            await Exec(admin, $"DROP ROLE IF EXISTS {role}");
        }
    }

    private static async Task<List<JsonElement>> ReadAsync(PgCatalog catalog, IReadOnlyList<PgInstance> instances)
    {
        var buffer = new ArrayBufferWriter<byte>();
        await catalog.TableStatsAsync(instances, new RowWriter(new RowSink(buffer)), CancellationToken.None);
        return Rows(buffer);
    }

    private static long Value(List<JsonElement> rows, string database, string table, string counter) =>
        rows.Single(r => r.GetProperty("database").GetString() == database && r.GetProperty("table_name").GetString() == table)
            .GetProperty(counter).GetInt64();

    private static async Task Exec(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
