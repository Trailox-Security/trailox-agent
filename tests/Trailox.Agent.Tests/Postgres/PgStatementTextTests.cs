using System.Buffers;
using System.Data;
using System.Text;
using System.Text.Json;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// <c>catalog_statement_text</c>: a counted statement leaves as its shape, whatever <c>storeRawQueryText</c> says. Each
/// value in these texts is made of Ж, which occurs nowhere else.
/// </summary>
public class PgStatementTextTests
{
    private static List<JsonElement> Rows(params (long Id, string? Query, bool Cut)[] stored)
    {
        var table = new DataTable();
        table.Columns.Add("queryid", typeof(long));
        table.Columns.Add("query", typeof(string));
        table.Columns.Add("cut", typeof(bool));
        foreach (var (id, query, cut) in stored)
        {
            table.Rows.Add(id, query ?? (object)DBNull.Value, query == null ? DBNull.Value : cut);
        }
        var buffer = new ArrayBufferWriter<byte>();
        var output = new RowWriter(new RowSink(buffer));
        using (var reader = table.CreateDataReader())
        {
            PgCatalog.WriteShapesAsync(reader, output, "orders", "2026-10-22", CancellationToken.None).GetAwaiter().GetResult();
        }
        output.Sink.Writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    [Theory]
    [InlineData("COMMENT ON TABLE customers IS 'Ж'", "COMMENT ON TABLE customers IS ?")]
    [InlineData("CREATE ROLE clerk LOGIN PASSWORD 'Ж'", "CREATE ROLE clerk LOGIN PASSWORD ?")]
    [InlineData("SET app.tenant = Ж", "SET app.tenant = ?")]
    [InlineData("DO $$ BEGIN PERFORM 1 FROM customers WHERE last_name = 'Ж'; END $$", "DO ?")]
    [InlineData("CREATE FUNCTION f() RETURNS text AS $f$ SELECT 'Ж' $f$ LANGUAGE sql", "CREATE FUNCTION f() RETURNS text AS ? LANGUAGE sql")]
    [InlineData("SELECT $€$Ж$€$ FROM t", "SELECT ? FROM t")]
    public void A_counted_statement_leaves_as_its_shape_under_its_own_id(string text, string shape)
    {
        var row = Assert.Single(Rows((-8_101_234_567_890_123L, text, false)));

        Assert.Equal(new[] { "queryid", "query", "instance", "snapshot_date" }, row.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(-8_101_234_567_890_123L, row.GetProperty("queryid").GetInt64());
        Assert.Equal(shape, row.GetProperty("query").GetString());
        Assert.Equal("orders", row.GetProperty("instance").GetString());
        Assert.Equal("2026-10-22", row.GetProperty("snapshot_date").GetString());
    }

    /// <summary>PostgreSQL cuts nothing; the agent reads the first 4,096 characters. A text longer than that is cut at its tail.</summary>
    [Fact]
    public void A_cut_text_ends_its_shape_at_the_cut()
    {
        var row = Assert.Single(Rows((1, "SELECT a FROM t WHERE b = 'Ж", true)));

        Assert.Equal("SELECT a FROM t WHERE b = ?", row.GetProperty("query").GetString());
    }

    [Theory]
    [InlineData("SELECT a FROM t WHERE b = 'Ж")]
    [InlineData("SELECT 1) FROM t")]
    [InlineData("SELECT $Ж FROM t")]
    public void A_text_postgres_would_not_accept_sends_no_row(string text)
    {
        var rows = Rows((1, text, false), (2, "SELECT 1", false));

        Assert.Equal(2, Assert.Single(rows).GetProperty("queryid").GetInt64());
    }

    /// <summary>The shape is the stored text's, not its redacted text's: a password with two possible ends stops it there.</summary>
    [Fact]
    public void The_shape_is_of_the_stored_text()
    {
        var row = Assert.Single(Rows((1, "ALTER ROLE a PASSWORD 'ab\\' LOGIN 'Ж'", false)));

        Assert.Equal("ALTER ROLE a PASSWORD ?", row.GetProperty("query").GetString());
    }

    [Fact]
    public void A_statement_whose_text_is_gone_keeps_its_row_with_no_text()
    {
        var row = Assert.Single(Rows((7, null, false)));

        Assert.Equal(7, row.GetProperty("queryid").GetInt64());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("query").ValueKind);
    }

    [Fact]
    public void The_read_says_whether_it_cut_the_text()
    {
        Assert.Contains("left(query, 4096) AS query, length(query) > 4096 AS cut", PgSql.StatementText, StringComparison.Ordinal);
    }
}
