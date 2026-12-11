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

    private static (List<JsonElement> Rows, PgWindowReader Reader) Run(bool shipText, params PgLogRecord[] records)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", Start, End, shipText, new RowSink(buffer));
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
        var reader = new PgWindowReader("db1", start, end, true, new RowSink(buffer));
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
        var reader = new PgWindowReader("db1", Start, End, true, new RowSink(buffer), english: english);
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
        var (rows, reader) = Run(true,
            R(Start - 1, "LOG", "statement: CREATE TABLE before (a int)"),
            R(Start, "LOG", "statement: CREATE TABLE first (a int)"),
            R(End - 1, "LOG", "statement: CREATE TABLE last (a int)"),
            R(End, "LOG", "statement: CREATE TABLE after (a int)"));

        Assert.Equal(new[] { "statement: CREATE TABLE first (a int)", "statement: CREATE TABLE last (a int)" },
            rows.SkipLast(1).Select(r => r.GetProperty("message").GetString()));
        Assert.Equal(2, Counts(rows).GetProperty("out_of_window").GetInt64());
        Assert.False(reader.Past);
    }

    [Fact]
    public void A_record_five_seconds_past_the_end_stops_the_read()
    {
        var (_, reader) = Run(true, R(End + PgWindowReader.StopMarginMicros - 1, "LOG", "x"));
        Assert.False(reader.Past);

        (_, reader) = Run(true, R(End + PgWindowReader.StopMarginMicros, "LOG", "x"));
        Assert.True(reader.Past);
    }

    [Fact]
    public void Only_the_logs_only_kinds_ship_and_the_rest_is_counted()
    {
        var (rows, _) = Run(true,
            R(Start, "LOG", "connection received: host=192.0.2.10 port=54170"),
            R(Start, "LOG", "connection authorized: user=app database=appdb application_name=psql"),
            R(Start, "LOG", "disconnection: session time: 0:00:01.000 user=app database=appdb host=192.0.2.10 port=54170"),
            R(Start, "FATAL", "password authentication failed for user \"app\"", "Connection matched file \"/etc/postgresql/17/main/pg_hba.conf\" line 120: \"host all all all scram-sha-256\""),
            R(Start, "ERROR", "permission denied for table cards", statement: "SELECT number FROM cards WHERE id = 4111"),
            R(Start, "LOG", "AUDIT: SESSION,1,1,DDL,CREATE TABLE,,,CREATE TABLE t (a int),<not logged>"),
            R(Start, "LOG", "checkpoint starting: time"),
            new PgLogRecord { TsMicros = long.MinValue, Level = "LOG", Message = "unreadable time" });

        Assert.Equal(new[] { "LOG", "LOG", "LOG", "FATAL", "summary" }, rows.Select(r => r.GetProperty("level").GetString()));
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains("4111", StringComparison.Ordinal));
        var counts = Counts(rows);
        Assert.Equal(1, counts.GetProperty("counted").GetProperty("audit").GetInt64());
        Assert.Equal(2, counts.GetProperty("counted").GetProperty("other").GetInt64());
        Assert.Equal(1, counts.GetProperty("unreadable").GetInt64());
        Assert.Equal(4, counts.GetProperty("shipped").GetInt64());
        Assert.StartsWith("Connection matched file", rows[3].GetProperty("detail").GetString());
    }

    [Fact]
    public void A_schema_statement_ships_its_command_redacted_text_and_never_its_parameters()
    {
        var (rows, _) = Run(true,
            R(Start, "LOG", "statement: CREATE ROLE etl LOGIN PASSWORD 'S3cret'"),
            R(Start, "LOG", "execute <unnamed>: ALTER ROLE etl PASSWORD 'An0ther'", detail: "Parameters: $1 = 'value'"));

        Assert.Equal("statement: CREATE ROLE etl LOGIN PASSWORD '<redacted>'", rows[0].GetProperty("message").GetString());
        Assert.Equal("CREATE ROLE", rows[0].GetProperty("command").GetString());
        Assert.Equal("execute <unnamed>: ALTER ROLE etl PASSWORD '<redacted>'", rows[1].GetProperty("message").GetString());
        Assert.Equal("ALTER ROLE", rows[1].GetProperty("command").GetString());
        Assert.Equal("ALTER ROLE etl PASSWORD ?", rows[1].GetProperty("detail").GetString());
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains("S3cret", StringComparison.Ordinal) || r.GetRawText().Contains("An0ther", StringComparison.Ordinal)
            || r.GetRawText().Contains("value", StringComparison.Ordinal));
    }

    /// <summary>
    /// A statement record's shape is its detail, with or without the text: every value masked, comments gone, names kept,
    /// and the prefix (statement: or execute name:) left out. Only the schema statement has a text to ship; the other two
    /// ship their shape alone, whatever the setting.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_statement_ships_its_shape_with_or_without_the_text(bool shipText)
    {
        var (rows, _) = Run(shipText,
            R(Start, "LOG", "statement: /* job 7 */ CREATE VIEW big_accounts AS SELECT * FROM accounts WHERE note = 'O''Brien'\n  AND limit_eur > 4111.5 AND id IN (1, 2, 3)"),
            R(Start, "LOG", "statement: /* job 8 */ UPDATE accounts SET note = 'O''Malley', limit_eur = 5222.5\n  WHERE id IN (1, 2, 3)"),
            R(Start, "LOG", "execute fetch from S_1/C_2: SELECT * FROM t WHERE a = $1 AND b = 'x'"));

        Assert.Equal("CREATE VIEW big_accounts AS SELECT * FROM accounts WHERE note = ? AND limit_eur > ? AND id IN (?)",
            rows[0].GetProperty("detail").GetString());
        Assert.Equal("UPDATE accounts SET note = ?, limit_eur = ? WHERE id IN (?)", rows[1].GetProperty("detail").GetString());
        Assert.Equal("SELECT * FROM t WHERE a = $1 AND b = ?", rows[2].GetProperty("detail").GetString());
        Assert.Equal(shipText, rows[0].GetProperty("message").GetString() != "");
        Assert.Equal(new[] { "", "" }, rows.Skip(1).Take(2).Select(r => r.GetProperty("message").GetString()));
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains("Malley", StringComparison.Ordinal)
            || r.GetRawText().Contains("5222", StringComparison.Ordinal) || r.GetRawText().Contains("job 8", StringComparison.Ordinal));
        if (!shipText)
        {
            Assert.DoesNotContain(rows, r => r.GetRawText().Contains("Brien", StringComparison.Ordinal)
                || r.GetRawText().Contains("4111", StringComparison.Ordinal) || r.GetRawText().Contains("job 7", StringComparison.Ordinal));
        }
    }

    // ------------------------------------------------------- whose text leaves ----

    /// <summary>A value someone typed into a statement that is no schema statement: it must be in no row.</summary>
    private const string Typed = "typed-value-7";

    private static JsonElement One(bool shipText, string message, string detail = "") =>
        Run(shipText, R(Start, "LOG", message, detail)).Rows[0];

    /// <summary>The row left as its command and shape only: no text, and the typed value nowhere in it.</summary>
    private static void AssertShapeOnly(JsonElement row, string command)
    {
        Assert.Equal("", row.GetProperty("message").GetString());
        Assert.Equal(command, row.GetProperty("command").GetString());
        Assert.NotEqual("", row.GetProperty("detail").GetString());
        Assert.DoesNotContain(Typed, row.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>
    /// What PostgreSQL logs at <c>log_statement = ddl</c> keeps its text, passwords removed: it says what was changed, and
    /// which role a statement names.
    /// </summary>
    [Theory]
    [InlineData("CREATE ROLE etl LOGIN PASSWORD 'S3cret'", "CREATE ROLE etl LOGIN PASSWORD '<redacted>'", "CREATE ROLE")]
    [InlineData("ALTER ROLE etl PASSWORD 'S3cret' VALID UNTIL '2027-01-01'", "ALTER ROLE etl PASSWORD '<redacted>' VALID UNTIL '2027-01-01'", "ALTER ROLE")]
    [InlineData("GRANT SELECT ON salaries TO analyst", null, "GRANT")]
    [InlineData("REVOKE ALL ON salaries FROM analyst", null, "REVOKE")]
    [InlineData("CREATE TABLE cards (id int, holder text DEFAULT 'none')", null, "CREATE TABLE")]
    [InlineData("ALTER TABLE cards ADD COLUMN note text", null, "ALTER TABLE")]
    [InlineData("DROP TABLE IF EXISTS cards", null, "DROP TABLE")]
    [InlineData("DROP OWNED BY old_owner", null, "DROP OWNED")]
    [InlineData("COMMENT ON TABLE cards IS 'card holders'", null, "COMMENT")]
    [InlineData("CREATE USER MAPPING FOR app SERVER s OPTIONS (user 'u', password 'S3cret')",
        "CREATE USER MAPPING FOR app SERVER s OPTIONS (user 'u', password '<redacted>')", "CREATE USER MAPPING")]
    [InlineData("ALTER DEFAULT PRIVILEGES IN SCHEMA s GRANT SELECT ON TABLES TO analyst", null, "ALTER DEFAULT PRIVILEGES")]
    [InlineData("ALTER SYSTEM SET log_statement = 'ddl'", null, "ALTER SYSTEM")]
    [InlineData("SECURITY LABEL FOR anon ON COLUMN cards.holder IS 'MASKED'", null, "SECURITY")]
    [InlineData("REASSIGN OWNED BY old_owner TO new_owner", null, "REASSIGN")]
    [InlineData("IMPORT FOREIGN SCHEMA remote FROM SERVER s INTO local", null, "IMPORT")]
    [InlineData("REFRESH MATERIALIZED VIEW daily_totals", null, "REFRESH")]
    [InlineData("CLUSTER cards USING cards_pkey", null, "CLUSTER")]
    public void A_schema_statement_keeps_its_text_with_passwords_removed(string statement, string? shipped, string command)
    {
        var row = One(true, "statement: " + statement);

        Assert.Equal("statement: " + (shipped ?? statement), row.GetProperty("message").GetString());
        Assert.Equal(command, row.GetProperty("command").GetString());
        Assert.NotEqual("", row.GetProperty("detail").GetString());
        Assert.DoesNotContain("S3cret", row.GetRawText(), StringComparison.Ordinal);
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
    public void An_insert_update_delete_merge_truncate_select_or_any_other_statement_ships_as_a_shape_only(string statement, string command)
    {
        AssertShapeOnly(One(true, "statement: " + statement), command);
    }

    [Fact]
    public void A_select_into_a_new_table_is_ddl_for_PostgreSQL_and_still_ships_as_a_shape_only()
    {
        var row = One(true, "statement: SELECT id, name INTO customers_copy FROM customers WHERE name = 'typed-value-7'");

        AssertShapeOnly(row, "SELECT");
        Assert.Equal("SELECT id, name INTO customers_copy FROM customers WHERE name = ?", row.GetProperty("detail").GetString());
    }

    /// <summary>
    /// PostgreSQL logs a PREPARE, an EXECUTE and an EXPLAIN ANALYZE at the level of the statement inside; a DO block and a
    /// called procedure can run anything. None of them says so in its first keyword.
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
    public void An_execute_prepare_explain_analyze_do_call_or_copy_ships_as_a_shape_only(string statement, string command)
    {
        AssertShapeOnly(One(true, "statement: " + statement), command);
    }

    /// <summary>A comment in front is no part of the statement: its words name no command, and its text does not leave.</summary>
    [Theory]
    [InlineData("/* CREATE TABLE */ INSERT INTO customers (name) VALUES ('typed-value-7')", "INSERT")]
    [InlineData("-- GRANT\nUPDATE customers SET name = 'typed-value-7'", "UPDATE")]
    [InlineData("/* typed-value-7 */ SELECT 1", "SELECT")]
    public void A_statement_that_is_no_schema_statement_and_starts_with_a_comment_ships_as_a_shape_only(string statement, string command)
    {
        AssertShapeOnly(One(true, "statement: " + statement), command);
    }

    [Theory]
    [InlineData("/* migration 42 */ CREATE TABLE cards (id int)")]
    [InlineData("-- migration 42\nGRANT SELECT ON cards TO analyst")]
    public void A_schema_statement_that_starts_with_a_comment_keeps_its_text(string statement)
    {
        Assert.Equal("statement: " + statement, One(true, "statement: " + statement).GetProperty("message").GetString());
    }

    /// <summary>
    /// 🔴 PostgreSQL's comments nest, so the whole of <c>/* a /* b */ CREATE ROLE x */</c> is one comment. Read as ending at the
    ///    first <c>*/</c>, the INSERT after it would pass for a CREATE ROLE and leave as typed.
    /// </summary>
    [Fact]
    public void A_nested_comment_that_holds_a_schema_keyword_does_not_make_what_follows_a_schema_statement()
    {
        var row = One(true, "statement: /* a /* b */ CREATE ROLE x */ INSERT INTO customers (name) VALUES ('typed-value-7')");

        Assert.Equal("", row.GetProperty("message").GetString());
        Assert.Equal("INSERT INTO customers (name) VALUES (?)", row.GetProperty("detail").GetString());
        Assert.DoesNotContain(Typed, row.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WITH moved AS (DELETE FROM customers WHERE name = 'typed-value-7' RETURNING *) INSERT INTO gone SELECT * FROM moved")]
    [InlineData("WITH t AS (SELECT 'typed-value-7' AS name) UPDATE customers SET name = t.name FROM t")]
    [InlineData("WITH t AS (SELECT 1) DELETE FROM customers WHERE name = 'typed-value-7'")]
    public void A_with_query_that_inserts_updates_or_deletes_ships_as_a_shape_only(string statement)
    {
        AssertShapeOnly(One(true, "statement: " + statement), "WITH");
    }

    /// <summary>
    /// 🔴 A client can send several statements as one text, and PostgreSQL logs that text once, whole, when any one of them
    ///    is to be logged: at <c>log_statement = ddl</c> a CREATE TABLE brings the INSERT after it into the log. The text
    ///    leaves only when every statement in it is a schema statement.
    /// </summary>
    [Theory]
    [InlineData("CREATE TABLE t (a int); CREATE INDEX t_a ON t (a);", true)]
    [InlineData("CREATE TABLE t (a int);", true)]
    [InlineData("CREATE TABLE t (a int); -- done", true)]
    [InlineData("CREATE TABLE t (a int);;\n", true)]
    [InlineData("COMMENT ON TABLE t IS 'a; b'", true)]
    [InlineData("CREATE TABLE \"a;b\" (c int)", true)]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql AS $$ SELECT 1; $$", true)]
    [InlineData("CREATE RULE r AS ON INSERT TO t DO ALSO (INSERT INTO seen VALUES (1); NOTIFY t)", true)]
    [InlineData("CREATE TABLE t (a text); INSERT INTO t VALUES ('typed-value-7')", false)]
    [InlineData("ALTER TABLE t ADD COLUMN b text; UPDATE t SET b = 'typed-value-7'", false)]
    [InlineData("INSERT INTO t VALUES ('typed-value-7'); CREATE TABLE u (a int)", false)]
    [InlineData("BEGIN; ALTER TABLE t ADD COLUMN b int; COMMIT", false)]
    [InlineData("CREATE TABLE t (a int); SELECT 'typed-value-7'", false)]
    [InlineData("CREATE TABLE t (a int); (SELECT 'typed-value-7')", false)]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END", false)]
    public void Several_statements_in_one_logged_text_keep_it_only_when_every_one_is_a_schema_statement(string statement, bool keeps)
    {
        var row = One(true, "statement: " + statement);

        Assert.Equal(keeps ? "statement: " + statement : "", row.GetProperty("message").GetString());
        Assert.NotEqual("", row.GetProperty("detail").GetString());
        if (!keeps)
        {
            Assert.DoesNotContain(Typed, row.GetRawText(), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 🔴 With <c>standard_conforming_strings</c> off the backslash escapes the quote, so the string is <c>'it\'s'</c> and an
    ///    INSERT follows it; with it on the string ends at the backslash. Where a statement ends cannot be told, so its text
    ///    stays, as its shape stops there.
    /// </summary>
    [Fact]
    public void A_schema_statement_with_a_string_whose_end_is_in_doubt_ships_as_a_shape_only()
    {
        var row = One(true, @"statement: COMMENT ON TABLE t IS 'it\'s'; INSERT INTO t VALUES ('typed-value-7')");

        AssertShapeOnly(row, "COMMENT");
        Assert.Equal("COMMENT ON TABLE t IS ?", row.GetProperty("detail").GetString());
    }

    /// <summary>
    /// 🔴 A script whose lines end with a carriage return alone, sent as one text. PostgreSQL ends the <c>--</c> comment at
    ///    the carriage return and runs the INSERT; read as ending at a line feed, the comment would hold the INSERT, and
    ///    the text would pass for schema statements only.
    /// </summary>
    [Theory]
    [InlineData("CREATE TABLE t (a int); -- seed\rINSERT INTO t VALUES ('typed-value-7')", "CREATE TABLE")]
    [InlineData("CREATE TABLE t (a int -- key\r, b text); INSERT INTO t VALUES (1, 'typed-value-7')", "CREATE TABLE")]
    [InlineData("ALTER TABLE t ADD c int;\r-- seed\rINSERT INTO t VALUES ('typed-value-7');\r", "ALTER TABLE")]
    public void A_statement_after_a_line_comment_that_a_carriage_return_ends_does_not_leave_as_typed(string statement, string command)
    {
        AssertShapeOnly(One(true, "statement: " + statement), command);
    }

    /// <summary>
    /// What stays as typed: a schema statement's own values, a query's among them. CREATE TABLE ... AS and CREATE
    /// MATERIALIZED VIEW are schema statements for PostgreSQL and here, and the query of a CREATE TABLE ... AS can be a
    /// write (in a WITH) or an EXECUTE with its arguments.
    /// </summary>
    [Theory]
    [InlineData("CREATE TABLE picked AS SELECT * FROM customers WHERE name = 'kept as typed'", "CREATE TABLE")]
    [InlineData("CREATE MATERIALIZED VIEW picked AS SELECT * FROM customers WHERE name = 'kept as typed'", "CREATE MATERIALIZED")]
    [InlineData("CREATE TABLE gone AS WITH d AS (DELETE FROM customers WHERE name = 'kept as typed' RETURNING *) SELECT * FROM d", "CREATE TABLE")]
    [InlineData("CREATE TEMP TABLE added AS EXECUTE add_customer('kept as typed', 4111)", "CREATE TABLE")]
    public void A_create_table_as_or_a_materialized_view_is_a_schema_statement_and_keeps_its_query_as_typed(string statement, string command)
    {
        var row = One(true, "statement: " + statement);

        Assert.Equal("statement: " + statement, row.GetProperty("message").GetString());
        Assert.Equal(command, row.GetProperty("command").GetString());
    }

    [Fact]
    public void An_execute_record_follows_the_same_rule_as_a_statement_record()
    {
        var (rows, _) = Run(true,
            R(Start, "LOG", "execute <unnamed>: INSERT INTO customers (name, note) VALUES ($1, 'typed-value-7')", detail: "Parameters: $1 = 'typed-value-7'"),
            R(Start, "LOG", "execute S_1: CREATE TABLE cards (id int)", detail: "Parameters: $1 = 'typed-value-7'"),
            R(Start, "LOG", "execute fetch from S_1/C_2: SELECT * FROM customers WHERE name = 'typed-value-7'"));

        AssertShapeOnly(rows[0], "INSERT");
        Assert.Equal("INSERT INTO customers (name, note) VALUES ($1, ?)", rows[0].GetProperty("detail").GetString());
        Assert.Equal("execute S_1: CREATE TABLE cards (id int)", rows[1].GetProperty("message").GetString());
        Assert.Equal("CREATE TABLE cards (id int)", rows[1].GetProperty("detail").GetString());
        AssertShapeOnly(rows[2], "SELECT");
        Assert.DoesNotContain(rows, r => r.GetRawText().Contains(Typed, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("statement: CREATE ROLE etl LOGIN PASSWORD 'S3cret'", "CREATE ROLE")]
    [InlineData("statement: CREATE TABLE cards (id int, holder text DEFAULT 'none')", "CREATE TABLE")]
    [InlineData("execute S_1: ALTER TABLE cards ADD COLUMN note text", "ALTER TABLE")]
    [InlineData("statement: INSERT INTO customers (name) VALUES ('typed-value-7')", "INSERT")]
    [InlineData("execute <unnamed>: SELECT * FROM customers WHERE name = 'typed-value-7'", "SELECT")]
    public void Without_statement_text_no_statement_of_either_kind_ships_its_text(string message, string command)
    {
        var row = One(false, message);

        AssertShapeOnly(row, command);
        Assert.DoesNotContain("S3cret", row.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>
    /// 🔴 The shape is the logged statement's, not the redacted text's. The redactor ends a password's string at the
    ///    farther of its two possible ends and reads on; read that way, ('a\', 'b') holds b as a word. The shape stops at
    ///    the string instead.
    /// </summary>
    [Fact]
    public void A_password_string_with_a_backslash_ends_the_shape()
    {
        var (rows, _) = Run(false, R(Start, "LOG", @"statement: ALTER ROLE r PASSWORD 'a\', 'Hunter2'"));

        Assert.Equal("ALTER ROLE r PASSWORD ?", rows[0].GetProperty("detail").GetString());
    }

    [Fact]
    public void Without_statement_text_a_statement_ships_its_command_and_shape_only()
    {
        var (rows, _) = Run(false, R(Start, "LOG", "statement: GRANT SELECT ON salaries TO analyst"));

        Assert.Equal("", rows[0].GetProperty("message").GetString());
        Assert.Equal("GRANT SELECT ON salaries TO analyst", rows[0].GetProperty("detail").GetString());
        Assert.Equal("GRANT", rows[0].GetProperty("command").GetString());
    }

    [Fact]
    public void A_long_text_is_cut_and_marked()
    {
        var (rows, _) = Run(true, R(Start, "LOG", "statement: CREATE VIEW v AS SELECT '" + new string('x', PgWindowReader.MaxTextChars) + "'"));

        Assert.Equal(PgWindowReader.MaxTextChars, rows[0].GetProperty("message").GetString()!.Length);
        Assert.Equal("CREATE VIEW v AS SELECT ?", rows[0].GetProperty("detail").GetString());
        Assert.True(rows[0].GetProperty("truncated").GetBoolean());
    }

    /// <summary>A long shape is cut where a pgaudit row's is, so a statement logged both ways has one shape.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_long_shape_is_cut_where_a_pgaudit_shape_is_and_marked(bool shipText)
    {
        var columns = string.Join(", ", Enumerable.Range(0, 3000).Select(i => $"column_{i}"));
        var (rows, _) = Run(shipText, R(Start, "LOG", $"statement: SELECT {columns} FROM t"));

        Assert.Equal(PgAuditGroups.MaxShapeChars, rows[0].GetProperty("detail").GetString()!.Length);
        Assert.True(rows[0].GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Every_column_is_in_every_row_and_stderr_has_no_application_name()
    {
        var (rows, _) = Run(true, R(Start, "LOG", "connection received: host=192.0.2.10 port=54170"));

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
}
