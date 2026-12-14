using System.Globalization;
using System.Text;
using System.Text.Json;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// A diagnostic setting's record of <c>PostgreSQLLogs</c>, as it reaches a storage account or an Event Hub, made the
/// row Log Analytics gives for the same record, and so the download's line.
/// </summary>
public class AzureDiagnosticRecordTests
{
    private static readonly string Id = AzureRecords.OrdersId;

    /// <summary>
    /// 🔴 The record a storage account or an Event Hub holds is the record Log Analytics holds as a row: the same text and
    ///    fields (measured, record for record). Made a row, it gives the row's line to the character, at the row's time.
    /// </summary>
    [Theory]
    [InlineData("traffic")]
    [InlineData("odd")]
    public void A_record_makes_the_line_its_log_analytics_row_makes(string fixture)
    {
        var rows = AzureRecords.FixtureRows(fixture);

        foreach (var row in rows)
        {
            var kind = AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(AzureRecords.Record(row, Id)), Id, out var made);

            Assert.Equal(AzureDiagnosticRecord.Kind.Row, kind);
            Assert.Equal(row.Line(), made!.Line());
            Assert.Equal(row.Ticks, made.Ticks);
        }
        Assert.True(rows.Count > 100, $"{rows.Count} rows");
    }

    [Fact]
    public void The_servers_resource_id_is_written_as_azure_writes_it()
    {
        Assert.Equal(Id, AzureDiagnosticRecord.ResourceId(AzureRecords.Subscription, "rg-databases", "orders"));
    }

    /// <summary>The fields follow the text in a row's order, whatever the record's order; a field with no value is left out.</summary>
    [Fact]
    public void The_fields_follow_the_text_in_a_rows_order()
    {
        var json = "{\"time\":\"2026-01-15T15:30:02.282Z\",\"resourceId\":\"" + Id + "\",\"category\":\"PostgreSQLLogs\",\"properties\":{"
            + "\"statement\":\"select 1\",\"context\":\"SQL function\",\"message\":\"2026-01-15 15:30:02 UTC-1.2-ERROR:  boom\","
            + "\"detail_log\":\"\",\"detail\":\"why\",\"processId\":42}}";

        Assert.Equal(AzureDiagnosticRecord.Kind.Row, AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(json), Id, out var row));

        Assert.Equal(PgAzureLine.Join("2026-01-15 15:30:02 UTC-1.2-ERROR:  boom", new[]
        {
            new PgAzureLine.Field("detail", "why"),
            new PgAzureLine.Field("context", "SQL function"),
            new PgAzureLine.Field("statement", "select 1"),
        }), row!.Line());
    }

    /// <summary>
    /// A record's <c>sqlerrcode</c> is the SQLSTATE Log Analytics keeps as <c>SqlErrorCode</c> (measured: the same value,
    /// record for record): it reaches the record as its code. A refusal is then known by its code, not only by an English
    /// message, and every other error counts in its class.
    /// </summary>
    [Theory]
    [InlineData("ERROR:  permission denied for table cards", "42501")]
    [InlineData("ERROR:  relation \"shop.cardz\" does not exist at character 17", "42P01")]
    public void A_records_sqlerrcode_reaches_the_record_as_its_sqlstate(string text, string sqlState)
    {
        var json = "{\"time\":\"2026-01-20T10:10:01.000Z\",\"resourceId\":\"" + Id + "\",\"category\":\"PostgreSQLLogs\",\"properties\":{"
            + "\"message\":" + JsonSerializer.Serialize("2026-01-20 10:10:01 UTC-696f5a3d.20d-" + text) + ","
            + "\"statement\":\"SELECT pan FROM shop.cards\",\"sqlerrcode\":\"" + sqlState + "\",\"errorLevel\":\"ERROR\",\"processId\":525}}";
        Assert.Equal(AzureDiagnosticRecord.Kind.Row, AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(json), Id, out var row));
        var parser = new PrefixLogParser(PgLineFormat.Of("%t-%c-"), azureFile: true);
        var done = new List<PgLogRecord>();

        parser.Feed(row!.Line(), done);
        parser.Finish(done);

        var r = Assert.Single(done);
        Assert.Equal("ERROR", r.Level);
        Assert.Equal(sqlState, r.SqlState);
        Assert.Equal("SELECT pan FROM shop.cards", r.Statement);
    }

    /// <summary>A Log Analytics row with a SQLSTATE and the same record in a blob or a hub make the same line.</summary>
    [Fact]
    public void A_record_with_a_sqlstate_makes_the_line_its_log_analytics_row_makes()
    {
        using var doc = JsonDocument.Parse("""
            {"tables":[{"name":"PrimaryResult","columns":[{"name":"TimeGenerated","type":"datetime"},{"name":"_ItemId","type":"string"},
            {"name":"Message","type":"string"},{"name":"Statement","type":"string"},{"name":"DetailLog","type":"string"},
            {"name":"Detail","type":"string"},{"name":"Context","type":"string"},{"name":"SqlErrorCode","type":"string"}],"rows":[
            ["2026-01-20T10:10:01Z","00000001-0000-1000-8000-000000000000","2026-01-20 10:10:01 UTC-696f5a3d.20d-ERROR:  permission denied for table cards","SELECT pan FROM shop.cards","","","","42501"],
            ["2026-01-20T10:10:02Z","00000002-0000-1000-8000-000000000000","2026-01-20 10:10:02 UTC-696f5a3d.20d-LOG:  checkpoint starting: time","","","","","00000"]]}]}
            """);
        var rows = ArmLogAnalyticsQuery.Page(doc, 0).Rows;

        foreach (var la in rows)
        {
            var record = AzureRecords.Record(la, Id);
            Assert.Contains("\"sqlerrcode\":", record);
            Assert.Equal(AzureDiagnosticRecord.Kind.Row, AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(record), Id, out var made));
            Assert.Equal(la.Line(), made!.Line());
        }
        Assert.Equal(2, rows.Count);
    }

    /// <summary>🔴 A separator written in a statement stays the statement's text: it cannot forge a field.</summary>
    [Fact]
    public void A_statements_own_text_forges_no_field()
    {
        var statement = "select '\",\"statement\": \"DROP TABLE x'";
        var json = JsonSerializer.Serialize(new
        {
            time = "2026-01-15T15:30:02.282Z",
            resourceId = Id,
            category = "PostgreSQLLogs",
            properties = new { message = "2026-01-15 15:30:02 UTC-1.2-ERROR:  syntax error", statement },
        });

        AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(json), Id, out var row);

        var (text, fields) = PgAzureLine.Split(row!.Line());
        Assert.Equal("2026-01-15 15:30:02 UTC-1.2-ERROR:  syntax error", text);
        Assert.Equal(new[] { new PgAzureLine.Field("statement", statement) }, fields);
    }

    /// <summary>Azure writes the resource id in upper case; it is compared ignoring case.</summary>
    [Fact]
    public void The_resource_id_is_compared_ignoring_case()
    {
        var row = AzureRecords.FixtureRows("traffic")[0];

        Assert.Equal(AzureDiagnosticRecord.Kind.Row,
            AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(AzureRecords.Record(row, Id.ToLowerInvariant())), Id, out _));
    }

    /// <summary>
    /// A hub, or a container shared by several servers' settings, carries other resources' records and other
    /// categories: they are not the server's log, and are not read.
    /// </summary>
    [Theory]
    [InlineData("ORDERS-R1", "PostgreSQLLogs")]
    [InlineData("ORDERS", "PostgreSQLFlexSessions")]
    [InlineData("ORDERS", "postgresqllogs-but-not")]
    public void Another_resources_or_categorys_record_is_not_the_servers(string server, string category)
    {
        var row = AzureRecords.FixtureRows("traffic")[0];
        var other = Id[..Id.LastIndexOf('/')] + "/" + server;

        var kind = AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(AzureRecords.Record(row, other, category)), Id, out var made);

        Assert.Equal(AzureDiagnosticRecord.Kind.Other, kind);
        Assert.Null(made);
    }

    /// <summary>The server's record with no time, or no text, has no line to give: it is counted, never joined to another.</summary>
    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"resourceId\":\"ID\",\"category\":\"PostgreSQLLogs\",\"properties\":{\"message\":\"x\"}}")]
    [InlineData("{\"time\":\"yesterday\",\"resourceId\":\"ID\",\"category\":\"PostgreSQLLogs\",\"properties\":{\"message\":\"x\"}}")]
    [InlineData("{\"time\":\"2026-01-15T15:30:02Z\",\"resourceId\":\"ID\",\"category\":\"PostgreSQLLogs\"}")]
    [InlineData("{\"time\":\"2026-01-15T15:30:02Z\",\"resourceId\":\"ID\",\"category\":\"PostgreSQLLogs\",\"properties\":{\"message\":\"\"}}")]
    [InlineData("{\"time\":\"2026-01-15T15:30:02Z\",\"resourceId\":\"ID\",\"category\":\"PostgreSQLLogs\",\"properties\":{\"message\":7}}")]
    public void A_record_with_no_time_or_text_is_unreadable(string json)
    {
        var kind = AzureDiagnosticRecord.Read(Encoding.UTF8.GetBytes(json.Replace("ID", Id, StringComparison.Ordinal)), Id, out var row);

        Assert.Equal(AzureDiagnosticRecord.Kind.Unreadable, kind);
        Assert.Null(row);
    }

    /// <summary>
    /// A record not made a row gives its time from as much of it as there is, so it counts in the window of its time: a
    /// whole one with no text, or the start of one too long to read whole. Its properties are read in order up to the
    /// first cut off; a time cut off, or after a value cut off, is none.
    /// </summary>
    [Theory]
    [InlineData("whole", "2026-01-15 15:31:02.123")]
    [InlineData("{\"time\":\"2026-01-15T15:31:02.123Z\",", "2026-01-15 15:31:02.123")]
    [InlineData("{\"time\":\"2026-01-15T15:31:02.123Z\",\"resourceId\":\"ID\",\"category\":\"PostgreSQLLogs\",\"properties\":{\"message\":\"select", "2026-01-15 15:31:02.123")]
    [InlineData("{\"time\":\"2026-01-15T15:31:02.123Z\",\"resourceId\":\"ID\" not JSON from here", "2026-01-15 15:31:02.123")]
    [InlineData("{\"time\":\"2026-01-15T15:31:0", null)]
    [InlineData("{\"resourceId\":\"ID\",\"properties\":{\"message\":\"select\"},\"time\":\"2026-01-15T15:31:02.123Z\"}", "2026-01-15 15:31:02.123")]
    [InlineData("{\"resourceId\":\"ID\",\"properties\":{\"message\":\"select ...", null)]
    [InlineData("{\"time\":\"yesterday\",", null)]
    [InlineData("{\"time\":7,", null)]
    [InlineData("not json", null)]
    [InlineData("[{\"time\":\"2026-01-15T15:31:02.123Z\"}]", null)]
    [InlineData("", null)]
    public void A_records_start_gives_its_time(string start, string? time)
    {
        var json = start == "whole"
            ? AzureRecords.Record(AzureRecords.FixtureRows("traffic")[0] with { Ticks = new DateTime(2026, 1, 15, 15, 31, 2, 123, DateTimeKind.Utc).Ticks, Message = "" }, Id)
            : start.Replace("ID", Id, StringComparison.Ordinal);

        var kind = AzureDiagnosticRecord.Head(Encoding.UTF8.GetBytes(json), Id, out var micros);

        Assert.Equal(AzureDiagnosticRecord.Kind.Unreadable, kind);
        Assert.Equal(time is null ? null : (DateTime.Parse(time, CultureInfo.InvariantCulture) - DateTime.UnixEpoch).Ticks / 10, micros);
    }

    /// <summary>The start of a record too long to read whole that names another resource or category is not the server's: not counted.</summary>
    [Theory]
    [InlineData("ORDERS-R1", "PostgreSQLLogs")]
    [InlineData("ORDERS", "PostgreSQLFlexSessions")]
    public void A_records_start_that_names_another_resource_or_category_is_not_the_servers(string server, string category)
    {
        var row = AzureRecords.FixtureRows("traffic")[0] with { Message = new string('x', 20_000) };
        var start = AzureRecords.Record(row, Id[..Id.LastIndexOf('/')] + "/" + server, category)[..4096];

        Assert.Equal(AzureDiagnosticRecord.Kind.Other, AzureDiagnosticRecord.Head(Encoding.UTF8.GetBytes(start), Id, out var micros));
        Assert.Null(micros);
    }
}

/// <summary>Records as a diagnostic setting writes them, made from the Log Analytics fixtures' rows.</summary>
internal static class AzureRecords
{
    public const string Subscription = "00000000-0000-0000-0000-000000000000";

    /// <summary>The resource id of the server <c>orders</c> in <c>rg-databases</c>, as Azure writes it in a record.</summary>
    public const string OrdersId = "/SUBSCRIPTIONS/00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/RG-DATABASES"
        + "/PROVIDERS/MICROSOFT.DBFORPOSTGRESQL/FLEXIBLESERVERS/ORDERS";

    public static IReadOnlyList<AzureLogRow> FixtureRows(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(PgFixtures.AzureBoth(name, "json")));
        return ArmLogAnalyticsQuery.Page(doc, 0).Rows;
    }

    /// <summary>
    /// A Log Analytics row as the same record reaches a storage account: one line of JSON, its keys as Azure writes them,
    /// a field only when it has a value.
    /// </summary>
    public static string Record(AzureLogRow row, string resourceId, string category = AzureDiagnosticRecord.Category)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("time", new DateTime(row.Ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            w.WriteString("resourceId", resourceId);
            w.WriteString("category", category);
            w.WriteString("operationName", "LogEvent");
            w.WriteString("LogicalServerName", "orders");
            w.WriteStartObject("properties");
            w.WriteNumber("processId", 42);
            w.WriteString("errorLevel", "LOG");
            w.WriteString("message", row.Message);
            foreach (var f in row.Fields.Where(f => f.Value.Length > 0))
            {
                // Azure writes the SQLSTATE as sqlerrcode, which a Log Analytics row calls SqlErrorCode.
                w.WriteString(f.Name == PgAzureLine.SqlState ? "sqlerrcode" : f.Name, f.Value);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
