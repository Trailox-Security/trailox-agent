using System.Buffers;
using System.Text;
using System.Text.Json;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>What one window ships: the Logs only kinds, by their own time, redacted and cut; everything else counted.</summary>
public class PgWindowReaderTests
{
    private const long Start = 1_792_649_400_000_000; // 2026-10-22 06:10:00 UTC
    private const long End = Start + 600_000_000;

    private static PgLogRecord R(long ts, string level, string message, string detail = "", string statement = "", int pid = 7) => new()
    {
        TsMicros = ts,
        Pid = pid,
        User = "app",
        Database = "appdb",
        RemoteHost = "192.0.2.10",
        RemotePort = "54170",
        Level = level,
        Message = message,
        Detail = detail,
        Statement = statement,
        Format = PgLogFormat.Stderr,
    };

    private static (List<JsonElement> Rows, PgWindowReader Reader) Run(params PgLogRecord[] records)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", Start, End, new RowSink(buffer));
        foreach (var r in records)
        {
            reader.Add(r);
        }
        reader.WriteCounts();
        var rows = Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        return (rows, reader);
    }

    private static JsonElement Counts(List<JsonElement> rows) => JsonDocument.Parse(rows[^1].GetProperty("message").GetString()!).RootElement;

    /// <summary>One stderr file read through its parser into one window, as the RDS reader does: the window's counts.</summary>
    private static JsonElement ReadFile(long start, long end, params string[] lines)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", start, end, new RowSink(buffer));
        var parser = new StderrLogParser();
        var done = new List<PgLogRecord>();
        foreach (var line in lines)
        {
            parser.Feed(line, done);
        }
        parser.Finish(done);
        done.ForEach(reader.Add);
        reader.WriteCounts();
        return Counts(Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList()).Clone();
    }

    /// <summary>
    /// 🔴 Every window that reads an RDS file reads it from its start, so the restore script's preamble
    ///    reached each of them and warned for a day. It counts once, in the window of its time, apart from unreadable.
    /// </summary>
    [Fact]
    public void A_files_preamble_counts_once_in_its_own_window_and_apart_from_unreadable()
    {
        string[] file =
        {
            "recovering 00000002.history",
            "archive 000000010000000000000004 is not yet downloaded",
            "2026-10-22 06:10:01 UTC::@:[431]:LOG:  database system is ready to accept read-only connections",
            "2026-10-22 06:20:01 UTC::@:[431]:LOG:  checkpoint starting: time",
        };

        var first = ReadFile(Start, End, file);
        var second = ReadFile(End, End + 600_000_000, file);

        Assert.Equal((2L, 0L, 2L), (first.GetProperty("preamble").GetInt64(), first.GetProperty("unreadable").GetInt64(),
            first.GetProperty("records").GetInt64()));
        Assert.Equal((0L, 0L), (second.GetProperty("preamble").GetInt64(), second.GetProperty("unreadable").GetInt64()));
    }

    /// <summary>
    /// 🔴 A server that writes German. Its sign-ins read as LOG records of no kind we know, so they are
    ///    counted unrecognised. On an English server unknown LOG records (checkpoints) stay other;
    ///    a translated level is no LOG record either way.
    /// </summary>
    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(true, 0, 2)]
    public void A_log_record_of_no_known_kind_is_unrecognised_only_where_the_server_is_not_english(bool english, int unrecognised, int other)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", Start, End, new RowSink(buffer), english: english);
        reader.Add(R(Start, "LOG", "Verbindung autorisiert: Benutzer=app Datenbank=appdb"));
        reader.Add(R(Start, "FEHLER", "Relation t existiert nicht"));
        reader.WriteCounts();

        var counted = Counts(Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList()).GetProperty("counted");
        Assert.Equal(unrecognised, counted.TryGetProperty("unrecognised", out var u) ? u.GetInt32() : 0);
        Assert.Equal(other, counted.GetProperty("other").GetInt32());
    }

    [Fact]
    public void Records_belong_to_the_window_by_their_own_time()
    {
        var (rows, reader) = Run(
            R(Start - 1, "LOG", "statement: CREATE TABLE before (a int)"),
            R(Start, "LOG", "statement: CREATE TABLE first (a int)"),
            R(End - 1, "LOG", "statement: CREATE TABLE last (a int)"),
            R(End, "LOG", "statement: CREATE TABLE after (a int)"));

        Assert.Equal(new[] { "CREATE TABLE first (a int)", "CREATE TABLE last (a int)" },
            rows.SkipLast(1).Select(r => r.GetProperty("detail").GetString()));
        Assert.Equal(2, Counts(rows).GetProperty("out_of_window").GetInt64());
        Assert.False(reader.Past);
    }

    [Fact]
    public void A_record_five_seconds_past_the_end_stops_the_read()
    {
        var (_, reader) = Run(R(End + PgWindowReader.StopMarginMicros - 1, "LOG", "x"));
        Assert.False(reader.Past);

        (_, reader) = Run(R(End + PgWindowReader.StopMarginMicros, "LOG", "x"));
        Assert.True(reader.Past);
    }

    [Fact]
    public void Only_the_logs_only_kinds_ship_and_the_rest_is_counted()
    {
        var (rows, _) = Run(
            R(Start, "LOG", "connection received: host=192.0.2.10 port=54170"),
            R(Start, "LOG", "connection authorized: user=app database=appdb application_name=psql"),
            R(Start, "LOG", "disconnection: session time: 0:00:01.000 user=app database=appdb host=192.0.2.10 port=54170"),
            R(Start, "FATAL", "password authentication failed for user \"app\"", "Connection matched file \"/etc/postgresql/17/main/pg_hba.conf\" line 120: \"host all all all scram-sha-256\""),
            R(Start, "ERROR", "permission denied for table cards", statement: "SELECT number FROM cards WHERE id = 4111"),
            R(Start, "LOG", "AUDIT: SESSION,1,1,DDL,CREATE TABLE,,,CREATE TABLE t (a int),<not logged>"),
            R(Start, "LOG", "checkpoint starting: time"),
            new PgLogRecord { TsMicros = long.MinValue, Level = "LOG", Message = "unreadable time" });

        Assert.Equal(new[] { "LOG", "LOG", "LOG", "FATAL", "ERROR", "summary" }, rows.Select(r => r.GetProperty("level").GetString()));
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains("4111", StringComparison.Ordinal));
        Assert.Equal("SELECT number FROM cards WHERE id = ?", rows[4].GetProperty("detail").GetString());
        var counts = Counts(rows);
        Assert.Equal(1, counts.GetProperty("counted").GetProperty("audit").GetInt64());
        Assert.Equal(1, counts.GetProperty("counted").GetProperty("other").GetInt64());
        Assert.Equal(1, counts.GetProperty("refusals").GetInt64());
        Assert.Equal(1, counts.GetProperty("unreadable").GetInt64());
        Assert.Equal(4, counts.GetProperty("shipped").GetInt64());
        Assert.StartsWith("Connection matched file", rows[3].GetProperty("detail").GetString());
    }

    // ------------------------------------------------- no statement's text leaves ----

    /// <summary>A value someone typed into a statement: it must be in no row.</summary>
    private const string Typed = "typed-value-7";

    private static JsonElement One(string message, string detail = "") => Run(R(Start, "LOG", message, detail)).Rows[0];

    /// <summary>The row left as its command and shape only: no text, and the typed value nowhere in it.</summary>
    private static void AssertShapeOnly(JsonElement row, string command)
    {
        Assert.Equal("", row.GetProperty("message").GetString());
        Assert.Equal(command, row.GetProperty("command").GetString());
        Assert.NotEqual("", row.GetProperty("detail").GetString());
        Assert.DoesNotContain(Typed, row.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_statement_ships_its_command_and_shape_and_never_its_text_or_parameters()
    {
        var (rows, _) = Run(
            R(Start, "LOG", "statement: CREATE ROLE etl LOGIN PASSWORD 'S3cret'"),
            R(Start, "LOG", "execute <unnamed>: ALTER ROLE etl PASSWORD 'An0ther'", detail: "Parameters: $1 = 'value'"));

        Assert.Equal("", rows[0].GetProperty("message").GetString());
        Assert.Equal("CREATE ROLE", rows[0].GetProperty("command").GetString());
        Assert.Equal("CREATE ROLE etl LOGIN PASSWORD ?", rows[0].GetProperty("detail").GetString());
        Assert.Equal("", rows[1].GetProperty("message").GetString());
        Assert.Equal("ALTER ROLE", rows[1].GetProperty("command").GetString());
        Assert.Equal("ALTER ROLE etl PASSWORD ?", rows[1].GetProperty("detail").GetString());
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains("S3cret", StringComparison.Ordinal) || r.GetRawText().Contains("An0ther", StringComparison.Ordinal)
            || r.GetRawText().Contains("value", StringComparison.Ordinal));
    }

    /// <summary>
    /// A statement record's shape is its detail: every value masked, comments gone, names kept, and the prefix
    /// (statement: or execute name:) left out.
    /// </summary>
    [Fact]
    public void A_statement_ships_its_shape()
    {
        var (rows, _) = Run(
            R(Start, "LOG", "statement: /* job 7 */ CREATE VIEW big_accounts AS SELECT * FROM accounts WHERE note = 'O''Brien'\n  AND limit_eur > 4111.5 AND id IN (1, 2, 3)"),
            R(Start, "LOG", "statement: /* job 8 */ UPDATE accounts SET note = 'O''Malley', limit_eur = 5222.5\n  WHERE id IN (1, 2, 3)"),
            R(Start, "LOG", "execute fetch from S_1/C_2: SELECT * FROM t WHERE a = $1 AND b = 'x'"));

        Assert.Equal("CREATE VIEW big_accounts AS SELECT * FROM accounts WHERE note = ? AND limit_eur > ? AND id IN (?)",
            rows[0].GetProperty("detail").GetString());
        Assert.Equal("UPDATE accounts SET note = ?, limit_eur = ? WHERE id IN (?)", rows[1].GetProperty("detail").GetString());
        Assert.Equal("SELECT * FROM t WHERE a = $1 AND b = ?", rows[2].GetProperty("detail").GetString());
        Assert.All(rows.SkipLast(1), r => Assert.Equal("", r.GetProperty("message").GetString()));
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains("Brien", StringComparison.Ordinal) || r.GetRawText().Contains("Malley", StringComparison.Ordinal)
            || r.GetRawText().Contains("4111", StringComparison.Ordinal) || r.GetRawText().Contains("5222", StringComparison.Ordinal)
            || r.GetRawText().Contains("job ", StringComparison.Ordinal));
    }

    /// <summary>What PostgreSQL logs at <c>log_statement = ddl</c> leaves as its command and shape too: names stay, values go.</summary>
    [Theory]
    [InlineData("CREATE ROLE etl LOGIN PASSWORD 'typed-value-7'", "CREATE ROLE etl LOGIN PASSWORD ?", "CREATE ROLE")]
    [InlineData("ALTER ROLE etl PASSWORD 'typed-value-7' VALID UNTIL '2027-01-01'", "ALTER ROLE etl PASSWORD ? VALID UNTIL ?", "ALTER ROLE")]
    [InlineData("GRANT SELECT ON salaries TO analyst", null, "GRANT")]
    [InlineData("REVOKE ALL ON salaries FROM analyst", null, "REVOKE")]
    [InlineData("CREATE TABLE cards (id int, holder text DEFAULT 'typed-value-7')", "CREATE TABLE cards (id int, holder text DEFAULT ?)", "CREATE TABLE")]
    [InlineData("ALTER TABLE cards ADD COLUMN note text", null, "ALTER TABLE")]
    [InlineData("DROP TABLE IF EXISTS cards", null, "DROP TABLE")]
    [InlineData("DROP OWNED BY old_owner", null, "DROP OWNED")]
    [InlineData("COMMENT ON TABLE cards IS 'typed-value-7'", "COMMENT ON TABLE cards IS ?", "COMMENT")]
    [InlineData("CREATE USER MAPPING FOR app SERVER s OPTIONS (user 'u', password 'typed-value-7')",
        "CREATE USER MAPPING FOR app SERVER s OPTIONS (user ?, password ?)", "CREATE USER MAPPING")]
    [InlineData("ALTER DEFAULT PRIVILEGES IN SCHEMA s GRANT SELECT ON TABLES TO analyst", null, "ALTER DEFAULT PRIVILEGES")]
    [InlineData("ALTER SYSTEM SET log_statement = 'ddl'", "ALTER SYSTEM SET log_statement = ?", "ALTER SYSTEM")]
    [InlineData("SECURITY LABEL FOR anon ON COLUMN cards.holder IS 'typed-value-7'", "SECURITY LABEL FOR anon ON COLUMN cards.holder IS ?", "SECURITY")]
    [InlineData("REASSIGN OWNED BY old_owner TO new_owner", null, "REASSIGN")]
    [InlineData("IMPORT FOREIGN SCHEMA remote FROM SERVER s INTO local", null, "IMPORT")]
    [InlineData("REFRESH MATERIALIZED VIEW daily_totals", null, "REFRESH")]
    [InlineData("CLUSTER cards USING cards_pkey", null, "CLUSTER")]
    [InlineData("CREATE TABLE picked AS SELECT * FROM customers WHERE name = 'typed-value-7'",
        "CREATE TABLE picked AS SELECT * FROM customers WHERE name = ?", "CREATE TABLE")]
    [InlineData("CREATE TEMP TABLE added AS EXECUTE add_customer('typed-value-7', 4111)", "CREATE TEMP TABLE added AS EXECUTE add_customer(?)", "CREATE TABLE")]
    public void A_schema_statement_ships_as_its_command_and_shape_too(string statement, string? shape, string command)
    {
        var row = One("statement: " + statement);

        AssertShapeOnly(row, command);
        Assert.Equal(shape ?? statement, row.GetProperty("detail").GetString());
    }

    /// <summary>What PostgreSQL logs only at <c>log_statement = mod</c> or <c>all</c>: no typed value of it leaves.</summary>
    [Theory]
    [InlineData("INSERT INTO customers (name) VALUES ('typed-value-7')", "INSERT")]
    [InlineData("UPDATE customers SET name = 'typed-value-7' WHERE id = 3", "UPDATE")]
    [InlineData("DELETE FROM customers WHERE name = 'typed-value-7'", "DELETE")]
    [InlineData("MERGE INTO customers c USING incoming i ON c.id = i.id WHEN MATCHED THEN UPDATE SET name = 'typed-value-7'", "MERGE")]
    [InlineData("TRUNCATE customers", "TRUNCATE")]
    [InlineData("SELECT * FROM customers WHERE name = 'typed-value-7'", "SELECT")]
    [InlineData("VALUES ('typed-value-7')", "VALUES")]
    [InlineData("TABLE customers", "TABLE")]
    [InlineData("(SELECT 'typed-value-7')", "")]
    [InlineData("SET app.tenant = 'typed-value-7'", "SET")]
    [InlineData("VACUUM customers", "VACUUM")]
    [InlineData("REINDEX TABLE customers", "REINDEX")]
    [InlineData("LOCK TABLE customers", "LOCK")]
    [InlineData("BEGIN", "BEGIN")]
    [InlineData("SELECT id, name INTO customers_copy FROM customers WHERE name = 'typed-value-7'", "SELECT")]
    public void An_insert_update_delete_merge_truncate_select_or_any_other_statement_ships_as_a_shape_only(string statement, string command)
    {
        AssertShapeOnly(One("statement: " + statement), command);
    }

    /// <summary>
    /// PostgreSQL logs a PREPARE, an EXECUTE and an EXPLAIN ANALYZE at the level of the statement inside; a DO block and a
    /// called procedure can run anything.
    /// </summary>
    [Theory]
    [InlineData("EXECUTE add_customer('typed-value-7', 4111)", "EXECUTE")]
    [InlineData("PREPARE add_customer (text) AS INSERT INTO customers (name, note) VALUES ($1, 'typed-value-7')", "PREPARE")]
    [InlineData("EXPLAIN ANALYZE CREATE TABLE picked AS SELECT * FROM customers WHERE name = 'typed-value-7'", "EXPLAIN")]
    [InlineData("EXPLAIN (ANALYZE, BUFFERS) UPDATE customers SET name = 'typed-value-7'", "EXPLAIN")]
    [InlineData("DO $$ BEGIN CREATE TABLE t (a text); INSERT INTO t VALUES ('typed-value-7'); END $$", "DO")]
    [InlineData("CALL add_customer('typed-value-7')", "CALL")]
    [InlineData("COPY customers FROM '/data/typed-value-7.csv'", "COPY")]
    [InlineData("COPY (SELECT * FROM customers WHERE name = 'typed-value-7') TO STDOUT", "COPY")]
    [InlineData("WITH moved AS (DELETE FROM customers WHERE name = 'typed-value-7' RETURNING *) INSERT INTO gone SELECT * FROM moved", "WITH")]
    public void An_execute_prepare_explain_analyze_do_call_copy_or_with_ships_as_a_shape_only(string statement, string command)
    {
        AssertShapeOnly(One("statement: " + statement), command);
    }

    /// <summary>
    /// A comment in front is no part of the statement: its words name no command, and its text does not leave. PostgreSQL's
    /// comments nest, so the whole of <c>/* a /* b */ CREATE ROLE x */</c> is one comment, and a <c>--</c> comment ends at
    /// a carriage return too.
    /// </summary>
    [Theory]
    [InlineData("/* CREATE TABLE */ INSERT INTO customers (name) VALUES ('typed-value-7')", "INSERT")]
    [InlineData("-- GRANT\nUPDATE customers SET name = 'typed-value-7'", "UPDATE")]
    [InlineData("/* typed-value-7 */ SELECT 1", "SELECT")]
    [InlineData("/* a /* b */ CREATE ROLE x */ INSERT INTO customers (name) VALUES ('typed-value-7')", "INSERT")]
    [InlineData("-- CREATE ROLE x\rINSERT INTO customers (name) VALUES ('typed-value-7')", "INSERT")]
    public void A_statement_that_starts_with_a_comment_ships_its_own_command_and_shape(string statement, string command)
    {
        AssertShapeOnly(One("statement: " + statement), command);
    }

    /// <summary>A client can send several statements as one text; PostgreSQL logs it once, whole, and it leaves as one shape.</summary>
    [Theory]
    [InlineData("CREATE TABLE t (a text); INSERT INTO t VALUES ('typed-value-7')", "CREATE TABLE t (a text); INSERT INTO t VALUES (?)", "CREATE TABLE")]
    [InlineData("BEGIN; ALTER TABLE t ADD COLUMN b int; COMMIT", "BEGIN; ALTER TABLE t ADD COLUMN b int; COMMIT", "BEGIN")]
    [InlineData("CREATE TABLE t (a int); (SELECT 'typed-value-7')", "CREATE TABLE t (a int); (SELECT ?)", "CREATE TABLE")]
    [InlineData("CREATE TABLE t (a int); -- seed\rINSERT INTO t VALUES ('typed-value-7')", "CREATE TABLE t (a int); INSERT INTO t VALUES (?)", "CREATE TABLE")]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END", "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT ?; END", "CREATE FUNCTION")]
    public void Several_statements_in_one_logged_text_leave_as_one_shape(string statement, string shape, string command)
    {
        var row = One("statement: " + statement);

        AssertShapeOnly(row, command);
        Assert.Equal(shape, row.GetProperty("detail").GetString());
    }

    /// <summary>
    /// 🔴 With <c>standard_conforming_strings</c> off the backslash escapes the quote, so the string is <c>'it\'s'</c> and an
    ///    INSERT follows it; with it on the string ends at the backslash. Where the string ends cannot be told, so the
    ///    shape stops there.
    /// </summary>
    [Fact]
    public void A_string_whose_end_is_in_doubt_ends_the_shape()
    {
        var row = One(@"statement: COMMENT ON TABLE t IS 'it\'s'; INSERT INTO t VALUES ('typed-value-7')");

        AssertShapeOnly(row, "COMMENT");
        Assert.Equal("COMMENT ON TABLE t IS ?", row.GetProperty("detail").GetString());
    }

    [Fact]
    public void An_execute_record_ships_as_its_command_and_shape()
    {
        var (rows, _) = Run(
            R(Start, "LOG", "execute <unnamed>: INSERT INTO customers (name, note) VALUES ($1, 'typed-value-7')", detail: "Parameters: $1 = 'typed-value-7'"),
            R(Start, "LOG", "execute S_1: CREATE TABLE cards (id int)", detail: "Parameters: $1 = 'typed-value-7'"),
            R(Start, "LOG", "execute fetch from S_1/C_2: SELECT * FROM customers WHERE name = 'typed-value-7'"));

        AssertShapeOnly(rows[0], "INSERT");
        Assert.Equal("INSERT INTO customers (name, note) VALUES ($1, ?)", rows[0].GetProperty("detail").GetString());
        AssertShapeOnly(rows[1], "CREATE TABLE");
        Assert.Equal("CREATE TABLE cards (id int)", rows[1].GetProperty("detail").GetString());
        AssertShapeOnly(rows[2], "SELECT");
    }

    /// <summary>
    /// 🔴 The shape is the logged statement's, not the redacted text's. The redactor ends a password's string at the
    ///    farther of its two possible ends and reads on; read that way, ('a\', 'b') holds b as a word. The shape stops at
    ///    the string instead.
    /// </summary>
    [Fact]
    public void A_password_string_with_a_backslash_ends_the_shape()
    {
        var (rows, _) = Run(R(Start, "LOG", @"statement: ALTER ROLE r PASSWORD 'a\', 'Hunter2'"));

        Assert.Equal("ALTER ROLE r PASSWORD ?", rows[0].GetProperty("detail").GetString());
    }

    // ------------------------------------------- what is counted and not sent ----

    /// <summary>
    /// 🔴 A function can write a line that reads as a statement record (<c>RAISE LOG 'statement: ...'</c>): PostgreSQL
    ///    writes a CONTEXT after it, which a statement it ran never has. Counted, not sent.
    /// </summary>
    [Fact]
    public void A_statement_record_with_a_context_is_counted_and_not_sent()
    {
        var record = R(Start, "LOG", "statement: SELECT 'typed-value-7'");
        record.HasContext = true;
        var (rows, _) = Run(record);

        Assert.Single(rows);
        var counts = Counts(rows);
        Assert.Equal(1, counts.GetProperty("counted").GetProperty("statement_context").GetInt64());
        Assert.Equal(0, counts.GetProperty("shipped").GetInt64());
    }

    /// <summary>
    /// 🔴 A text that starts with no word a statement starts with, or that PostgreSQL would not accept whole, was not read as
    ///    the server wrote it: a record that starts inside another one's string, or an execute whose name holds ": ".
    ///    Counted, not sent.
    /// </summary>
    [Theory]
    [InlineData("statement: typed-value-7', 'x') RETURNING id")]
    [InlineData("execute a: b'c: SELECT * FROM t WHERE name = 'typed-value-7'")]
    [InlineData("statement: n := (SELECT count(*) FROM t WHERE name = 'typed-value-7')")]
    [InlineData("statement: SELECT 1) FROM t WHERE name = 'typed-value-7'")]
    [InlineData("statement: SELECT * FROM t WHERE name = 'typed-value-7")]
    [InlineData("statement: SELECT $typed FROM t")]
    public void A_text_that_is_not_one_statement_as_postgres_read_it_is_counted_and_not_sent(string message)
    {
        var (rows, _) = Run(R(Start, "LOG", message));

        Assert.Single(rows);
        var counts = Counts(rows);
        Assert.Equal(1, counts.GetProperty("counted").GetProperty("statement_unread").GetInt64());
        Assert.Equal(0, counts.GetProperty("shipped").GetInt64());
    }

    /// <summary>A text its reader cut (RDS's note says so) is read up to the note, and its shape ends where the cut leaves a string open.</summary>
    [Fact]
    public void A_text_the_reader_cut_is_shaped_up_to_its_note()
    {
        var (rows, _) = Run(R(Start, "LOG", "statement: SELECT * FROM customers WHERE name = 'typed-va" + RdsLogReader.TruncatedNote + "lue-7'"));

        AssertShapeOnly(rows[0], "SELECT");
        Assert.Equal("SELECT * FROM customers WHERE name = ?", rows[0].GetProperty("detail").GetString());
        Assert.True(rows[0].GetProperty("truncated").GetBoolean());
    }

    // ----------------------------------------------------------------- cuts ----

    [Fact]
    public void A_long_text_is_cut_and_marked()
    {
        var (rows, _) = Run(
            R(Start, "FATAL", "role \"" + new string('x', PgWindowReader.MaxTextChars) + "\" does not exist"),
            R(Start, "LOG", "statement: CREATE VIEW v AS SELECT '" + new string('x', PgWindowReader.MaxTextChars) + "'"));

        Assert.Equal(PgWindowReader.MaxTextChars, rows[0].GetProperty("message").GetString()!.Length);
        Assert.True(rows[0].GetProperty("truncated").GetBoolean());
        Assert.Equal("CREATE VIEW v AS SELECT ?", rows[1].GetProperty("detail").GetString());
        Assert.False(rows[1].GetProperty("truncated").GetBoolean());
    }

    /// <summary>A long shape is cut where a pgaudit row's is, so a statement logged both ways has one shape.</summary>
    [Fact]
    public void A_long_shape_is_cut_where_a_pgaudit_shape_is_and_marked()
    {
        var columns = string.Join(", ", Enumerable.Range(0, 3000).Select(i => $"column_{i}"));
        var (rows, _) = Run(R(Start, "LOG", $"statement: SELECT {columns} FROM t"));

        Assert.Equal(PgAuditGroups.MaxShapeChars, rows[0].GetProperty("detail").GetString()!.Length);
        Assert.True(rows[0].GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Every_column_is_in_every_row_and_stderr_has_no_application_name()
    {
        var (rows, _) = Run(R(Start, "LOG", "connection received: host=192.0.2.10 port=54170"));

        var names = rows[0].EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "instance", "ts", "pid", "user", "database", "remote_host", "remote_port", "level", "sql_state",
            "application_name", "session_id", "message", "detail", "command", "format", "truncated", "audit_class", "objects",
            "event_count" }, names);
        Assert.Equal(names, rows[1].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("application_name").ValueKind);
        Assert.Equal("2026-10-22T06:10:00.000000Z", rows[0].GetProperty("ts").GetString());
        Assert.Equal("stderr", rows[0].GetProperty("format").GetString());
    }

    [Theory]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT 1", "CREATE VIEW")]
    [InlineData("  -- migration 42\n  grant select on t to r", "GRANT")]
    [InlineData("/* tool */ alter role r password 'x'", "ALTER ROLE")]
    [InlineData("DROP TABLE IF EXISTS t", "DROP TABLE")]
    [InlineData("CREATE UNIQUE INDEX CONCURRENTLY i ON t (a)", "CREATE INDEX")]
    [InlineData("CREATE MATERIALIZED VIEW m AS SELECT 1", "CREATE MATERIALIZED")]
    [InlineData("CREATE USER MAPPING FOR app SERVER s OPTIONS (password 'x')", "CREATE USER MAPPING")]
    [InlineData("ALTER DEFAULT PRIVILEGES IN SCHEMA s GRANT SELECT ON TABLES TO r", "ALTER DEFAULT PRIVILEGES")]
    [InlineData("CREATE USER app_reader", "CREATE USER")]
    [InlineData("/* a /* CREATE ROLE x */ b */ INSERT INTO t VALUES (1)", "INSERT")]
    [InlineData("-- DROP TABLE x\rUPDATE t SET a = 1", "UPDATE")]
    [InlineData("CREATE \"TABLE\" x (a int)", "CREATE")]
    [InlineData("(SELECT 1)", "")]
    [InlineData("", "")]
    public void The_command_is_the_first_keyword_and_the_object_kind(string sql, string command)
    {
        Assert.Equal(command, PgCommand.Of(sql));
    }

    [Theory]
    [InlineData("2026-10-22 06:10:00 UTC:192.0.2.10(1):a@d:[1]:LOG:  x", 1_792_649_400_000_000L)]
    [InlineData("2026-10-22 06:10:00.250 UTC:192.0.2.10(1):a@d:[1]:LOG:  x", 1_792_649_400_250_000L)]
    public void The_time_of_a_stderr_line_is_read_from_its_prefix(string line, long micros)
    {
        Assert.Equal(micros, PgWindowReader.StderrTime(line));
    }

    [Theory]
    [InlineData("\tcontinuation of a statement")]
    [InlineData("2026 was a year, UTC: in a statement's text")]
    [InlineData("")]
    public void A_continuation_line_has_no_time(string line)
    {
        Assert.Null(PgWindowReader.StderrTime(line));
    }


    /// <summary>The words PostgreSQL 13 to 18 start a statement with (MERGE from 15): anything else is no statement.</summary>
    [Theory]
    [InlineData("SELECT 1", true)]
    [InlineData("  /* job */ -- note\n  select 1", true)]
    [InlineData("((SELECT 1))", true)]
    [InlineData("; INSERT INTO t VALUES (1)", true)]
    [InlineData("WITH a AS (SELECT 1) SELECT * FROM a", true)]
    [InlineData("MERGE INTO t USING s ON true WHEN MATCHED THEN DELETE", true)]
    [InlineData("analyse t", true)]
    [InlineData("SECURITY LABEL ON TABLE t IS NULL", true)]
    [InlineData("", true)]
    [InlineData("Ж', 'Ж') RETURNING id", false)]
    [InlineData("b'c: SELECT 'Ж'", false)]
    [InlineData("n := (SELECT count(*) FROM t)", false)]
    [InlineData("\"select\" 1", false)]
    [InlineData("'Ж'", false)]
    [InlineData("some_name", false)]
    [InlineData("/* a /* b */ SELECT */ Ж', 'x')", false)]
    [InlineData("\u017Felect 'Ж'", false)]
    [InlineData("\u0131nsert INTO t VALUES ('Ж')", false)]
    public void A_statement_starts_with_a_word_postgres_starts_one_with(string sql, bool starts)
    {
        Assert.Equal(starts, PgCommand.StartsStatement(sql));
    }

    [Fact]
    public void Every_word_a_statement_starts_with_passes()
    {
        string[] first =
        {
            "ABORT", "ALTER", "ANALYSE", "ANALYZE", "BEGIN", "CALL", "CHECKPOINT", "CLOSE", "CLUSTER", "COMMENT", "COMMIT", "COPY",
            "CREATE", "DEALLOCATE", "DECLARE", "DELETE", "DISCARD", "DO", "DROP", "END", "EXECUTE", "EXPLAIN", "FETCH", "GRANT",
            "IMPORT", "INSERT", "LISTEN", "LOAD", "LOCK", "MERGE", "MOVE", "NOTIFY", "PREPARE", "REASSIGN", "REFRESH", "REINDEX",
            "RELEASE", "RESET", "REVOKE", "ROLLBACK", "SAVEPOINT", "SECURITY", "SELECT", "SET", "SHOW", "START", "TABLE",
            "TRUNCATE", "UNLISTEN", "UPDATE", "VACUUM", "VALUES", "WITH",
        };
        Assert.All(first, w => Assert.True(PgCommand.StartsStatement(w + " x"), w));
        Assert.All(first, w => Assert.True(PgCommand.StartsStatement(w.ToLowerInvariant() + "\n\tx"), w));
    }
}
