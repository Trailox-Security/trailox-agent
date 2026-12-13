using System.Buffers;
using System.Text;
using System.Text.Json;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// Statements the server refused for want of a privilege (42501): one row per minute, session and shape, with the code,
/// the command and the shape, never the message, DETAIL or CONTEXT. Every other ERROR is counted per SQLSTATE class.
/// </summary>
public class PgRefusalsTests
{
    private const long Start = 1_768_903_800_000_000; // 2026-01-20 10:10:00 UTC
    private const long End = Start + 600_000_000;

    /// <summary>A value someone typed into a statement: it must be in no row.</summary>
    private const string Typed = "typed-value-7";

    private static PgLogRecord R(long ts, string message, string sqlState = "42501", string statement = "", string session = "s1",
        int pid = 7, bool context = false, bool serverContext = false, string detail = "") => new()
    {
        TsMicros = ts,
        Pid = pid,
        User = "app",
        Database = "appdb",
        RemoteHost = "192.0.2.10",
        RemotePort = "54170",
        Level = "ERROR",
        SqlState = sqlState,
        SessionId = session,
        ApplicationName = "psql",
        Message = message,
        Detail = detail,
        Statement = statement,
        HasContext = context,
        ServerContext = serverContext,
        Format = PgLogFormat.Csv,
    };

    private static List<JsonElement> Rows(ArrayBufferWriter<byte> buffer) =>
        Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    private static List<JsonElement> Run(bool english, params PgLogRecord[] records)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", Start, End, new RowSink(buffer), english: english);
        foreach (var r in records)
        {
            reader.Add(r);
        }
        reader.WriteCounts();
        return Rows(buffer);
    }

    private static List<JsonElement> Run(params PgLogRecord[] records) => Run(true, records);

    private static JsonElement Counts(List<JsonElement> rows) => JsonDocument.Parse(rows[^1].GetProperty("message").GetString()!).RootElement;

    private static long Counted(List<JsonElement> rows, string key) =>
        Counts(rows).GetProperty("counted").TryGetProperty(key, out var v) ? v.GetInt64() : 0;

    private static string S(JsonElement row, string name) => row.GetProperty(name).GetString()!;

    [Fact]
    public void A_refused_statement_ships_its_code_command_and_shape_and_never_its_text_or_message()
    {
        var rows = Run(R(Start, "permission denied for table cards", statement: $"SELECT pan FROM shop.cards WHERE pan = '{Typed}'"));

        var row = Assert.Single(rows.SkipLast(1));
        Assert.Equal("ERROR", S(row, "level"));
        Assert.Equal("42501", S(row, "sql_state"));
        Assert.Equal("", S(row, "message"));
        Assert.Equal("SELECT pan FROM shop.cards WHERE pan = ?", S(row, "detail"));
        Assert.Equal("SELECT", S(row, "command"));
        Assert.Equal("app", S(row, "user"));
        Assert.Equal("appdb", S(row, "database"));
        Assert.Equal("s1", S(row, "session_id"));
        Assert.Equal("psql", S(row, "application_name"));
        Assert.Equal("", S(row, "audit_class"));
        Assert.Equal(0, row.GetProperty("objects").GetArrayLength());
        Assert.Equal(1, row.GetProperty("event_count").GetInt64());
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains(Typed, StringComparison.Ordinal));
        Assert.Equal(1, Counts(rows).GetProperty("refusals").GetInt64());
        Assert.Equal(1, Counts(rows).GetProperty("refusal_rows").GetInt64());
    }

    [Fact]
    public void Refusals_of_one_session_and_shape_group_per_minute()
    {
        var rows = Run(
            R(Start + 1_000_000, "permission denied for table cards", statement: "SELECT pan FROM shop.cards WHERE id = 1"),
            R(Start + 2_000_000, "permission denied for table cards", statement: "SELECT pan FROM shop.cards WHERE id = 2"),
            R(Start + 3_000_000, "permission denied for table cards", statement: "SELECT pan FROM shop.cards WHERE id = 3"),
            R(Start + 4_000_000, "permission denied for table cards", statement: "SELECT pan FROM shop.cards WHERE id = 4", session: "s2", pid: 8),
            R(Start + 61_000_000, "permission denied for table cards", statement: "SELECT pan FROM shop.cards WHERE id = 5"));

        var groups = rows.SkipLast(1).Select(r => (S(r, "session_id"), S(r, "ts"), r.GetProperty("event_count").GetInt64())).ToList();
        Assert.Equal(new[]
        {
            ("s1", "2026-01-20T10:10:01.000000Z", 3L),
            ("s2", "2026-01-20T10:10:04.000000Z", 1L),
            ("s1", "2026-01-20T10:11:01.000000Z", 1L),
        }, groups);
        Assert.Equal(5, Counts(rows).GetProperty("refusals").GetInt64());
    }

    [Fact]
    public void A_refusal_with_no_statement_ships_with_no_shape()
    {
        var row = Run(R(Start, "permission denied for table cards")).First();

        Assert.Equal("42501", S(row, "sql_state"));
        Assert.Equal("", S(row, "detail"));
        Assert.Equal("", S(row, "command"));
        Assert.Equal(1, row.GetProperty("event_count").GetInt64());
    }

    [Fact]
    public void A_refused_text_that_is_not_one_statement_ships_with_no_shape_and_is_counted()
    {
        var rows = Run(R(Start, "permission denied for table cards", statement: $"pan = '{Typed}'"));

        Assert.Equal("", S(rows[0], "detail"));
        Assert.Equal(1, Counted(rows, "refusal_unread"));
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains(Typed, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_other_error_is_counted_per_class_and_never_sent()
    {
        var rows = Run(
            R(Start, "duplicate key value violates unique constraint \"cards_pkey\"", "23505", $"INSERT INTO shop.cards VALUES (1, '{Typed}')",
                detail: $"Key (pan)=({Typed}) already exists."),
            R(Start, $"invalid input syntax for type integer: \"{Typed}\"", "22P02"),
            R(Start, $"relation \"shop.{Typed}\" does not exist", "42P01"),
            R(Start, "canceling statement due to statement timeout", "57014"),
            R(Start, $"relation \"{Typed}\" does not exist", ""));

        Assert.Single(rows);
        Assert.Equal(1, Counted(rows, "error_23"));
        Assert.Equal(1, Counted(rows, "error_22"));
        Assert.Equal(1, Counted(rows, "error_42"));
        Assert.Equal(1, Counted(rows, "error_57"));
        Assert.Equal(1, Counted(rows, "error"));
        Assert.Equal(0, Counted(rows, "other"));
        Assert.DoesNotContain(Typed, rows[0].GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>PostgreSQL's English messages for insufficient_privilege, as 13 to 18 write them (measured).</summary>
    [Theory]
    [InlineData("permission denied for table cards")]
    [InlineData("permission denied for schema shop")]
    [InlineData("permission denied for sequence seq")]
    [InlineData("permission denied for function pg_read_file")]
    [InlineData("must be owner of table cards")]
    [InlineData("new row violates row-level security policy for table \"rls\"")]
    [InlineData("permission denied to set role \"other\"")]
    [InlineData("permission denied to set parameter \"work_mem\"")]
    [InlineData("permission denied to create role")]
    [InlineData("permission denied to COPY to a file")]
    [InlineData("must be superuser to execute ALTER SYSTEM command")]
    [InlineData("must be superuser or a member of the pg_write_server_files role to COPY to a file")]
    [InlineData("permission denied")]
    public void A_log_without_the_code_gives_42501_from_an_english_message(string message)
    {
        var rows = Run(R(Start, message, sqlState: ""));

        Assert.Equal("42501", S(rows[0], "sql_state"));
        Assert.Equal("", S(rows[0], "message"));
    }

    [Theory]
    [InlineData("Permission denied")]
    [InlineData("permission deniedness")]
    [InlineData("relation \"permission denied for table t\" does not exist")]
    [InlineData("must be owned by someone")]
    public void Another_message_gives_no_code(string message)
    {
        var rows = Run(R(Start, message, sqlState: ""));

        Assert.Single(rows);
        Assert.Equal(1, Counted(rows, "error"));
    }

    /// <summary>
    /// 🔴 A function can RAISE the very text: <c>RAISE EXCEPTION 'permission denied for table t'</c> writes it with SQLSTATE
    ///    P0001 and a CONTEXT whose first line is the function's. Without the code in the log, the message is read only
    ///    when no CONTEXT follows it, or the CONTEXT starts with the server's own line; and only on an English server.
    /// </summary>
    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public void A_message_is_read_for_its_code_only_where_it_is_the_servers(bool context, bool serverContext, bool english, bool refusal)
    {
        var rows = Run(english, R(Start, "permission denied for table cards", sqlState: "", context: context, serverContext: serverContext));

        Assert.Equal(refusal ? 2 : 1, rows.Count);
        Assert.Equal(refusal ? 0 : 1, Counted(rows, "error"));
    }

    [Fact]
    public void A_code_in_the_log_is_taken_as_it_is()
    {
        var rows = Run(
            R(Start, "permission denied for table cards", statement: "SELECT f()", context: true),
            R(Start, "permission denied for table cards", sqlState: "P0001", statement: "SELECT g()", context: true));

        Assert.Equal(2, rows.Count);
        Assert.Equal("SELECT f()", S(rows[0], "detail"));
        Assert.Equal(1, Counted(rows, "error_P0"));
    }

    [Theory]
    [InlineData("SQL statement \"SELECT pan FROM shop.cards\"", true)]
    [InlineData("unnamed portal with parameters: $1 = '1'", true)]
    [InlineData("portal \"p1\" with parameters: $1 = '1'", true)]
    [InlineData("PL/pgSQL function f() line 1 at RAISE", false)]
    [InlineData("SQL function \"f\" statement 1", false)]
    public void The_first_line_of_a_context_says_whose_the_message_is(string firstLine, bool servers)
    {
        Assert.Equal(servers, PgRefusals.IsServerContext(firstLine));
    }

    [Fact]
    public void The_stderr_parser_reads_whose_a_context_is_from_its_first_line()
    {
        const string prefix = "2026-01-20 10:10:01 UTC:192.0.2.10(54170):app@appdb:[7]:";
        var parser = new StderrLogParser();
        var done = new List<PgLogRecord>();
        foreach (var line in new[]
        {
            prefix + "ERROR:  permission denied for table t",
            prefix + "CONTEXT:  PL/pgSQL function f() line 1 at RAISE",
            "\tSQL statement \"SELECT f()\"",
            prefix + "STATEMENT:  SELECT f()",
            prefix + "ERROR:  permission denied for table cards",
            prefix + "CONTEXT:  SQL statement \"SELECT pan FROM shop.cards\"",
            "\tPL/pgSQL function inline_code_block line 1 at PERFORM",
            prefix + "STATEMENT:  DO $$ BEGIN PERFORM pan FROM shop.cards; END $$",
        })
        {
            parser.Feed(line, done);
        }
        parser.Finish(done);

        Assert.Equal(new[] { (true, false), (true, true) }, done.Select(r => (r.HasContext, r.ServerContext)));
    }

    [Fact]
    public void A_minute_past_its_group_cap_ships_one_other_row_with_its_count()
    {
        var records = Enumerable.Range(0, PgRefusals.GroupCap + 5)
            .Select(i => R(Start, "permission denied for table cards", statement: "SELECT 1", session: $"s{i}", pid: i))
            .ToArray();

        var rows = Run(records);

        var other = rows[^2];
        Assert.Equal(PgRefusals.GroupCap + 2, rows.Count);
        Assert.Equal(MinuteAggregator.Other, S(other, "audit_class"));
        Assert.Equal("", S(other, "user"));
        Assert.Equal("", S(other, "detail"));
        Assert.Equal("42501", S(other, "sql_state"));
        Assert.Equal(5, other.GetProperty("event_count").GetInt64());
        Assert.Equal(5, Counts(rows).GetProperty("refusal_overflow").GetInt64());
    }

    // ------------------------------------------------------- the measured cases ----

    /// <summary>
    /// The 16 cases measured on PostgreSQL 17, in the three formats the agent reads (stderr with the default RDS prefix,
    /// which carries no SQLSTATE; csvlog; jsonlog): every refusal ships, with the same shape from each format, and no typed
    /// value (TV01 to TV15, seed-a) leaves.
    /// </summary>
    [Theory]
    [InlineData("log")]
    [InlineData("csv")]
    [InlineData("json")]
    public void The_measured_cases_ship_their_refusals_as_shapes_only(string extension)
    {
        var rows = ReadFixture(extension);

        var refusals = rows.SkipLast(1).ToList();
        Assert.All(refusals, r =>
        {
            Assert.Equal("ERROR", S(r, "level"));
            Assert.Equal("42501", S(r, "sql_state"));
            Assert.Equal("", S(r, "message"));
        });
        Assert.Equal(new[]
        {
            "SELECT pan FROM shop.cards WHERE pan = ?",
            "SELECT ?; SELECT pan FROM shop.cards WHERE pan = ?",
            "SELECT pan FROM shop.cards WHERE pan = $1",
            "DO ?",
            "SELECT pan FROM shop.cards WHERE id = ?",
            "INSERT INTO shop.cards VALUES (?)",
            "SELECT pan FROM shop.cards WHERE pan = $1",
            "SELECT * FROM shop.cards",
        }, refusals.Select(r => S(r, "detail")));
        Assert.Equal(new[] { "app", "app", "app", "app", "app2", "app", "app3", "app" }, refusals.Select(r => S(r, "user")));
        Assert.DoesNotMatch("TV[0-9]|seed-a", string.Join("\n", rows.Select(r => r.GetRawText())));
        Assert.Equal(8, Counts(rows).GetProperty("refusals").GetInt64());
        var errors = Counts(rows).GetProperty("counted").EnumerateObject()
            .Where(p => p.Name.StartsWith("error", StringComparison.Ordinal))
            .ToDictionary(p => p.Name, p => p.Value.GetInt64());
        Assert.Equal(extension == "log"
            ? new Dictionary<string, long> { ["error"] = 8 }
            : new Dictionary<string, long> { ["error_22"] = 2, ["error_23"] = 2, ["error_42"] = 3, ["error_57"] = 1 }, errors);
    }

    private static List<JsonElement> ReadFixture(string extension)
    {
        PgLogParser parser = extension switch
        {
            "csv" => new CsvLogParser(),
            "json" => new JsonLogParser(),
            _ => new StderrLogParser(),
        };
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", Start, End, new RowSink(buffer));
        var done = new List<PgLogRecord>();
        foreach (var line in File.ReadLines(PgFixtures.Errors(extension)))
        {
            parser.Feed(line, done);
        }
        parser.Finish(done);
        done.ForEach(reader.Add);
        reader.WriteCounts();
        return Rows(buffer);
    }

    // --------------------------------------------------------------------- Azure ----

    [Fact]
    public void Log_analytics_is_asked_for_the_sqlstate_in_both_tables()
    {
        var specific = ArmLogAnalyticsQuery.RowsQuery(new AzureLogTarget(AzureLogTables.ResourceSpecific), null, 0, 1, null, 50);
        var legacy = ArmLogAnalyticsQuery.RowsQuery(new AzureLogTarget(AzureLogTables.AzureDiagnostics), null, 0, 1, null, 50);

        Assert.Contains("SqlErrorCode = tostring(column_ifexists('SqlErrorCode', ''))", specific);
        Assert.Contains("SqlErrorCode = tostring(column_ifexists('sqlerrcode_s', ''))", legacy);
    }

    [Fact]
    public void A_log_analytics_rows_sqlstate_reaches_the_record()
    {
        using var doc = JsonDocument.Parse("""
            {"tables":[{"name":"PrimaryResult","columns":[{"name":"TimeGenerated","type":"datetime"},{"name":"_ItemId","type":"string"},
            {"name":"Message","type":"string"},{"name":"Statement","type":"string"},{"name":"DetailLog","type":"string"},
            {"name":"Detail","type":"string"},{"name":"Context","type":"string"},{"name":"SqlErrorCode","type":"string"}],"rows":[
            ["2026-01-20T10:10:01Z","00000001-0000-1000-8000-000000000000","2026-01-20 10:10:01 UTC-696f5a3d.20d-ERROR:  permission denied for table cards","SELECT pan FROM shop.cards","","","","42501"]]}]}
            """);
        var row = ArmLogAnalyticsQuery.Page(doc, 0).Rows.Single();
        var parser = new PrefixLogParser(PgLineFormat.Of("%t-%c-"), azureFile: true);
        var done = new List<PgLogRecord>();

        parser.Feed(row.Line(), done);
        parser.Finish(done);

        var r = Assert.Single(done);
        Assert.Equal("ERROR", r.Level);
        Assert.Equal("42501", r.SqlState);
        Assert.Equal("SELECT pan FROM shop.cards", r.Statement);
    }
}
