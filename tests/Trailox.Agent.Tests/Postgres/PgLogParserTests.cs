using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// The three log formats, as PostgreSQL 13-18 and RDS write them. Every address is from
/// the documentation ranges; nothing here comes from a real server.
/// </summary>
public class PgLogParserTests
{
    private static readonly long T0 = new DateTimeOffset(2026, 10, 22, 6, 10, 1, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000;

    private static List<PgLogRecord> Parse(PgLogFormat format, string text, out long malformed)
    {
        var parser = PgLogParser.For(format);
        var done = new List<PgLogRecord>();
        foreach (var line in text.Split('\n'))
        {
            parser.Feed(line, done);
        }
        parser.Finish(done);
        malformed = parser.Malformed;
        return done;
    }

    private static List<PgLogRecord> Stderr(string text) => Parse(PgLogFormat.Stderr, text, out _);

    [Fact]
    public void Rds_prefix_gives_time_address_user_database_pid_and_level()
    {
        var r = Stderr("2026-10-22 06:10:01 UTC:192.0.2.10(54170):[unknown]@[unknown]:[7642]:LOG:  connection received: host=192.0.2.10 port=54170").Single();

        Assert.Equal(T0, r.TsMicros);
        Assert.Equal("192.0.2.10", r.RemoteHost);
        Assert.Equal("54170", r.RemotePort);
        Assert.Equal("[unknown]", r.User);
        Assert.Equal("[unknown]", r.Database);
        Assert.Equal(7642, r.Pid);
        Assert.Equal("LOG", r.Level);
        Assert.Equal(PgRecordKind.ConnectionReceived, r.Kind);
        Assert.Null(r.ApplicationName);
    }

    [Fact]
    public void Milliseconds_ipv6_local_and_background_prefixes_are_read()
    {
        var records = Stderr(string.Join('\n',
            "2026-10-22 06:10:01.250 UTC:2001:db8::5(5432):app_user@appdb:[11]:LOG:  disconnection: session time: 0:00:00.046 user=app_user database=appdb host=2001:db8::5 port=5432",
            "2026-10-22 06:10:01 UTC:[local]:postgres@postgres:[12]:LOG:  statement: CREATE TABLE t (a int)",
            "2026-10-22 06:10:01 UTC::@:[13]:LOG:  checkpoint starting: time"));

        Assert.Equal(T0 + 250_000, records[0].TsMicros);
        Assert.Equal("2001:db8::5", records[0].RemoteHost);
        Assert.Equal("5432", records[0].RemotePort);
        Assert.Equal(PgRecordKind.Disconnection, records[0].Kind);
        Assert.Equal("[local]", records[1].RemoteHost);
        Assert.Equal("postgres", records[1].User);
        Assert.Equal(PgRecordKind.Statement, records[1].Kind);
        Assert.Equal("", records[2].RemoteHost);
        Assert.Equal("", records[2].User);
        Assert.Equal(PgRecordKind.Other, records[2].Kind);
    }

    [Fact]
    public void A_user_name_with_at_signs_splits_at_the_last_one()
    {
        var r = Stderr("2026-10-22 06:10:01 UTC:192.0.2.10(1):alice@example.com@appdb:[7]:LOG:  connection authorized: user=alice@example.com database=appdb").Single();

        Assert.Equal("alice@example.com", r.User);
        Assert.Equal("appdb", r.Database);
        Assert.Equal(PgRecordKind.ConnectionAuthorized, r.Kind);
    }

    [Theory]
    // 14 and 15 (and 13).
    [InlineData("Connection matched pg_hba.conf line 97: \"host all all 192.0.2.0/24 scram-sha-256\"")]
    // 16, 17, 18 and RDS 17.
    [InlineData("Connection matched file \"/rdsdbdata/config/pg_hba.conf\" line 13: \"host all all 0.0.0.0/0 md5\"")]
    public void A_fatal_and_its_detail_are_one_record_in_both_hint_wordings(string hint)
    {
        var records = Stderr(string.Join('\n',
            "2026-10-22 06:10:01 UTC:192.0.2.10(54170):nobody@appdb:[7642]:FATAL:  password authentication failed for user \"nobody\"",
            "2026-10-22 06:10:01 UTC:192.0.2.10(54170):nobody@appdb:[7642]:DETAIL:  Role \"nobody\" does not exist.",
            "\t" + hint,
            "2026-10-22 06:10:02 UTC:192.0.2.10(54171):app@appdb:[7643]:LOG:  connection received: host=192.0.2.10 port=54171"));

        Assert.Equal(2, records.Count);
        var fatal = records[0];
        Assert.Equal(PgRecordKind.Fatal, fatal.Kind);
        Assert.Equal("nobody", fatal.User);
        Assert.Equal("Role \"nobody\" does not exist.\n\t" + hint, fatal.Detail);
    }

    [Fact]
    public void A_detail_of_another_pid_is_not_joined()
    {
        var records = Stderr(string.Join('\n',
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):a@d:[1]:FATAL:  password authentication failed for user \"a\"",
            "2026-10-22 06:10:01 UTC:192.0.2.11(2):b@d:[2]:DETAIL:  Role \"b\" does not exist."));

        Assert.Equal(2, records.Count);
        Assert.Equal("", records[0].Detail);
        Assert.Equal("DETAIL", records[1].Level);
        Assert.Equal(PgRecordKind.Other, records[1].Kind);
    }

    [Fact]
    public void An_error_keeps_its_statement_apart_and_a_statement_keeps_its_lines()
    {
        var records = Stderr(string.Join('\n',
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[5]:ERROR:  permission denied for table orders",
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[5]:STATEMENT:  SELECT * FROM orders WHERE card = '4111'",
            "2026-10-22 06:10:02 UTC:192.0.2.10(1):app@appdb:[5]:LOG:  statement: CREATE TABLE t (",
            "\ta int,",
            "\tb text",
            "\t)"));

        Assert.Equal("SELECT * FROM orders WHERE card = '4111'", records[0].Statement);
        Assert.Equal("permission denied for table orders", records[0].Message);
        Assert.Equal(PgRecordKind.Other, records[0].Kind);
        Assert.Equal("statement: CREATE TABLE t (\n\ta int,\n\tb text\n\t)", records[1].Message);
    }

    private static List<PgLogRecord> Feed(PgLogParser parser, params string[] lines)
    {
        var done = new List<PgLogRecord>();
        foreach (var line in lines)
        {
            parser.Feed(line, done);
        }
        parser.Finish(done);
        return done;
    }

    /// <summary>
    /// 🔴 PostgreSQL starts every further line of a record with a TAB. A line with no prefix and no TAB is not the record's
    ///    (another program's output, a line of a prefix the server no longer writes): it is counted at the record's time,
    ///    and joins no statement, no refused sign-in and no sign-in line.
    /// </summary>
    [Theory]
    [InlineData("LOG", "statement: SELECT a FROM t WHERE b = 1")]
    [InlineData("FATAL", "password authentication failed for user \"nobody\"")]
    [InlineData("LOG", "connection authorized: user=app database=appdb")]
    public void A_line_without_a_tab_joins_no_record_and_is_counted(string level, string message)
    {
        var lines = new[]
        {
            $"2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[5]:{level}:  {message}",
            "\tAND c = 2",
            "Ж', 'Ж') RETURNING id",
            "",
            "2026-10-22 06:10:02 UTC:192.0.2.10(1):app@appdb:[5]:LOG:  checkpoint starting: time",
        };
        foreach (var parser in new PgLogParser[] { new StderrLogParser(), new PrefixLogParser(PgLineFormat.Of(StderrLogParser.RdsPrefix)) })
        {
            var done = Feed(parser, lines);

            var records = done.Where(r => r.UnreadLines == 0).ToList();
            Assert.Equal(new[] { message + "\n\tAND c = 2", "checkpoint starting: time" }, records.Select(r => r.Message));
            Assert.Equal((1, false, T0), (done.Single(r => r.UnreadLines > 0).UnreadLines, done.Single(r => r.UnreadLines > 0).Preamble,
                done.Single(r => r.UnreadLines > 0).TsMicros));
            Assert.DoesNotContain(records, r => (r.Message + r.Detail + r.Statement).Contains('Ж'));
            Assert.Equal(0, parser.Malformed);
        }
    }

    /// <summary>
    /// 🔴 After a line that is no record's, the lines with a TAB that follow are that line's (a statement over several
    ///    lines, in a prefix the server no longer writes), not the record's before it: each is counted and joins nothing.
    /// </summary>
    [Theory]
    [InlineData("LOG", "statement: SELECT a FROM t WHERE b = 1")]
    [InlineData("FATAL", "password authentication failed for user \"nobody\"")]
    [InlineData("LOG", "connection authorized: user=app database=appdb")]
    public void After_a_line_that_is_no_records_its_tab_lines_join_nothing(string level, string message)
    {
        var lines = new[]
        {
            $"2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[5]:{level}:  {message}",
            "\tAND c = 2",
            "2026-10-22 06:10:01.000 UTC [5] app@appdb LOG:  statement: INSERT INTO n VALUES ('Ж",
            "\tЖ Ж'); -- Ж",
            "\tЖ",
            "2026-10-22 06:10:02 UTC:192.0.2.10(1):app@appdb:[5]:LOG:  checkpoint starting: time",
        };
        foreach (var parser in new PgLogParser[] { new StderrLogParser(), new PrefixLogParser(PgLineFormat.Of(StderrLogParser.RdsPrefix)) })
        {
            var done = Feed(parser, lines);

            var records = done.Where(r => r.UnreadLines == 0).ToList();
            Assert.Equal(new[] { message + "\n\tAND c = 2", "checkpoint starting: time" }, records.Select(r => r.Message));
            Assert.Equal(3, done.Sum(r => r.UnreadLines));
            Assert.All(done.Where(r => r.UnreadLines > 0), r => Assert.Equal(T0, r.TsMicros));
            Assert.DoesNotContain(records, r => (r.Message + r.Detail + r.Statement).Contains('Ж'));
            Assert.Equal(0, parser.Malformed);
        }
    }

    /// <summary>
    /// 🔴 PostgreSQL writes no empty line inside a record (a line break in a text is followed by a TAB): an empty line ends
    ///    the record before it, and the lines with a TAB after it join nothing.
    /// </summary>
    [Fact]
    public void An_empty_line_ends_the_record_before_it()
    {
        var lines = new[]
        {
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[5]:LOG:  connection authorized: user=app database=appdb",
            "",
            "\tЖ",
        };
        foreach (var parser in new PgLogParser[] { new StderrLogParser(), new PrefixLogParser(PgLineFormat.Of(StderrLogParser.RdsPrefix)) })
        {
            var done = Feed(parser, lines);

            Assert.Equal("connection authorized: user=app database=appdb", done.Single(r => r.UnreadLines == 0).Message);
            Assert.Equal(1, done.Sum(r => r.UnreadLines));
        }
    }

    /// <summary>
    /// 🔴 With a prefix that starts with a name (%u, %d, %a), a line that starts with a TAB and reads as a record can be
    ///    a statement's next line or the record of a name that starts with a TAB (a refused client chooses its user name).
    ///    The reader cannot tell which: such a line starts no record, joins none, and is counted.
    /// </summary>
    [Fact]
    public void A_line_that_starts_with_a_tab_starts_no_record()
    {
        var done = Feed(new PrefixLogParser(PgLineFormat.Of("%u %m [%p] ")),
            "alice 2026-10-22 06:10:01.000 UTC [5] LOG:  statement: SELECT 'a",
            "\tadmin 2026-10-22 06:10:01.000 UTC [6] LOG:  statement: DROP TABLE accounts'");

        var record = Assert.Single(done, r => r.UnreadLines == 0);
        Assert.Equal("statement: SELECT 'a", record.Message);
        Assert.Equal("alice", record.User);
        Assert.Equal((1, T0), (done.Sum(r => r.UnreadLines), done.Single(r => r.UnreadLines > 0).TsMicros));
    }

    [Fact]
    public void A_name_that_starts_with_a_tab_adds_nothing_to_the_record_before_it()
    {
        var done = Feed(new PrefixLogParser(PgLineFormat.Of("%u@%d %m [%p] ")),
            "app@appdb 2026-10-22 06:10:01.000 UTC [5] LOG:  connection authorized: user=app database=appdb",
            "\tЖ@appdb 2026-10-22 06:10:01.000 UTC [6] FATAL:  password authentication failed for user \"\tЖ\"",
            "\tЖ",
            "app@appdb 2026-10-22 06:10:02.000 UTC [5] LOG:  statement: SELECT 1",
            "\tFROM t");

        Assert.Equal(new[] { "connection authorized: user=app database=appdb", "statement: SELECT 1\n\tFROM t" },
            done.Where(r => r.UnreadLines == 0).Select(r => r.Message));
        Assert.Equal(2, done.Sum(r => r.UnreadLines));
    }

    /// <summary>Azure's download writes a record on one line: a line that starts no record continues none, with a TAB or without.</summary>
    [Fact]
    public void In_azures_download_no_line_continues_a_record()
    {
        var done = Feed(new PrefixLogParser(PgLineFormat.Of("%t-%c-"), azureFile: true),
            "2026-10-22 06:10:01 UTC-6968c80d.423-LOG:  statement: SELECT a FROM t",
            "\tWHERE b = 'Ж'",
            "Ж");

        Assert.Equal("statement: SELECT a FROM t", done.Single(r => r.UnreadLines == 0).Message);
        Assert.Equal(2, done.Where(r => r.UnreadLines > 0).Sum(r => r.UnreadLines));
        Assert.All(done.Where(r => r.UnreadLines > 0), r => Assert.Equal(T0, r.TsMicros));
    }

    [Theory]
    [InlineData("execute <unnamed>: CREATE TABLE flyway_schema_history (a int)")]
    [InlineData("execute S_1: ALTER TABLE t ADD COLUMN b int")]
    [InlineData("execute fetch from S_2/C_3: CREATE INDEX i ON t (a)")]
    public void Ddl_from_the_extended_protocol_is_an_execute_record(string message)
    {
        var r = Stderr("2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[5]:LOG:  " + message).Single();

        Assert.Equal(PgRecordKind.Execute, r.Kind);
        Assert.DoesNotContain("execute", PgRecordKinds.StatementText(r.Message), StringComparison.Ordinal);
    }

    [Fact]
    public void Rds_long_prefix_gives_sqlstate_session_and_an_application_name_with_colons()
    {
        var records = Stderr(string.Join('\n',
            "2026-10-22 06:10:01.500 UTC:192.0.2.10(54170):app@appdb:[7642]:4:00000:2026-10-22 06:00:00 UTC:3/12:0:6712a.1b:etl:job:7:LOG:  statement: GRANT SELECT ON t TO r",
            "2026-10-22 06:10:01.600 UTC:::@:[99]:1:00000:2026-10-22 06:00:00 UTC::0:6712a.2c:LOG:  checkpoint complete"));

        Assert.Equal("etl:job:7", records[0].ApplicationName);
        Assert.Equal("00000", records[0].SqlState);
        Assert.Equal("6712a.1b", records[0].SessionId);
        Assert.Equal(PgRecordKind.Statement, records[0].Kind);
        Assert.Equal("", records[1].ApplicationName);
        Assert.Equal("6712a.2c", records[1].SessionId);
    }

    [Fact]
    public void A_zone_that_is_not_utc_cannot_be_read_and_counts_once()
    {
        var records = Parse(PgLogFormat.Stderr, "2026-10-22 09:10:01 IDT:192.0.2.10(1):a@d:[1]:LOG:  connection received: host=192.0.2.10 port=1", out var malformed);

        // The record with no time is the window's one unreadable record; the parser does not count it again.
        Assert.Equal(long.MinValue, records.Single().TsMicros);
        Assert.Equal(0, malformed);
    }

    /// <summary>
    /// 🔴 A new RDS replica's first file starts with its restore script's lines, which have no prefix. They
    ///    are a preamble, not unreadable records, at the time of the file's first record, so one window counts them.
    /// </summary>
    [Fact]
    public void Lines_before_the_first_record_are_a_preamble_at_its_time()
    {
        var done = Parse(PgLogFormat.Stderr, string.Join('\n',
            "recovering 00000002.history",
            "archive 000000010000000000000004 is not yet downloaded, exiting restore_command",
            "2026-10-22 06:10:01 UTC::@:[431]:LOG:  database system is ready to accept read-only connections"), out var malformed);

        Assert.Equal((2, true, T0), (done[0].UnreadLines, done[0].Preamble, done[0].TsMicros));
        Assert.Equal("database system is ready to accept read-only connections", done[1].Message);
        Assert.Equal(0, malformed);
    }

    [Fact]
    public void A_file_of_preamble_only_takes_the_files_time_or_counts_as_before()
    {
        var parser = new StderrLogParser(fileStartMicros: T0 - 1_000_000);
        var done = new List<PgLogRecord>();
        parser.Feed("recovering 00000002.history", done);
        parser.Finish(done);
        Assert.Equal((1, true, T0 - 1_000_000), (done.Single().UnreadLines, done.Single().Preamble, done.Single().TsMicros));

        // A name with no time (Red Hat's postgresql-Mon.log): no window to place the line in, so it counts as it did.
        Assert.Empty(Parse(PgLogFormat.Stderr, "recovering 00000002.history", out var malformed));
        Assert.Equal(1, malformed);
    }

    [Fact]
    public void A_record_with_a_prefix_we_do_not_know_counts_once_with_its_lines()
    {
        var done = Parse(PgLogFormat.Stderr, string.Join('\n',
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):a@d:[9]:SOMETHING ELSE",
            "\tits second line",
            "\tits third line"), out var malformed);

        Assert.Equal((1, false, T0), (done.Single().UnreadLines, done.Single().Preamble, done.Single().TsMicros));
        Assert.Equal(0, malformed);
    }

    /// <summary>After a record of a prefix we do not know, a line with no TAB is not its line: it counts on its own.</summary>
    [Fact]
    public void After_a_record_we_do_not_know_a_line_without_a_tab_counts_on_its_own()
    {
        var done = Parse(PgLogFormat.Stderr, string.Join('\n',
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):a@d:[9]:SOMETHING ELSE",
            "\tits second line",
            "another program's line"), out var malformed);

        Assert.Equal(new[] { 1, 1 }, done.Select(r => r.UnreadLines));
        Assert.All(done, r => Assert.Equal((false, T0), (r.Preamble, r.TsMicros)));
        Assert.Equal(0, malformed);
    }

    /// <summary>
    /// 🔴 A refused client chooses its user name, and the pid is read from the first ":[digits]:". A name that puts there
    ///    a number no int holds, or digits of another script, followed by a level, stopped the read of the file at that
    ///    line, on every run. The line is one we cannot read, as a prefix we do not know is: it counts once, its TAB line
    ///    with it, and the lines around it are read.
    /// </summary>
    [Theory]
    [InlineData("x:[99999999999]:FATAL: y")]
    [InlineData("x:[2147483648]:1:28P01:2026-10-22 06:10:01 UTC::0:6712a.1b:FATAL: y")]
    [InlineData("x:[٣]:FATAL: y")]
    public void A_pid_that_is_not_an_int_is_one_unread_line_and_the_lines_around_it_are_read(string user)
    {
        var done = Parse(PgLogFormat.Stderr, string.Join('\n',
            "2026-10-22 06:10:01 UTC:192.0.2.10(1):app@appdb:[4]:LOG:  connection authorized: user=app database=appdb",
            $"2026-10-22 06:10:01 UTC:192.0.2.10(2):{user}@appdb:[5]:FATAL:  password authentication failed for user \"{user}\"",
            "\tits second line",
            "2026-10-22 06:10:02 UTC:192.0.2.10(3):app@appdb:[6]:LOG:  connection received: host=192.0.2.10 port=3"), out var malformed);

        var unread = Assert.Single(done, r => r.UnreadLines > 0);
        Assert.Equal((1, false, T0), (unread.UnreadLines, unread.Preamble, unread.TsMicros));
        Assert.Equal(new[] { 4, 6 }, done.Where(r => r.UnreadLines == 0).Select(r => r.Pid));
        Assert.Equal(0, malformed);
    }

    private static string Csv(params string[] fields) =>
        string.Join(',', fields.Select(f => f.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + f.Replace("\"", "\"\"") + "\"" : f));

    private static string[] CsvFields(int columns, string message, string app = "psql", string detail = "", string from = "192.0.2.10:54170")
    {
        var f = new string[columns];
        Array.Fill(f, "");
        f[0] = "2026-10-22 06:10:01.250 UTC";
        f[1] = "alice";
        f[2] = "appdb";
        f[3] = "7642";
        f[4] = from;
        f[5] = "6712a.1b";
        f[11] = message.StartsWith("password", StringComparison.Ordinal) ? "FATAL" : "LOG";
        f[12] = "00000";
        f[13] = message;
        f[14] = detail;
        f[22] = app;
        if (columns > 23)
        {
            f[23] = "client backend";
        }
        return f;
    }

    [Theory]
    [InlineData(24)] // PostgreSQL 13
    [InlineData(26)] // PostgreSQL 14-18
    public void Csvlog_reads_13_and_14_to_18(int columns)
    {
        var r = Parse(PgLogFormat.Csv, Csv(CsvFields(columns, "connection authorized: user=alice database=appdb application_name=psql")), out var malformed).Single();

        Assert.Equal(0, malformed);
        Assert.Equal(T0 + 250_000, r.TsMicros);
        Assert.Equal("192.0.2.10", r.RemoteHost);
        Assert.Equal("54170", r.RemotePort);
        Assert.Equal("psql", r.ApplicationName);
        Assert.Equal("6712a.1b", r.SessionId);
        Assert.Equal(PgRecordKind.ConnectionAuthorized, r.Kind);
    }

    [Fact]
    public void Csvlog_fields_span_lines_and_keep_doubled_quotes_and_an_empty_application_name()
    {
        var statement = "statement: CREATE VIEW v AS\nSELECT 'a,b' AS \"quoted\"\nFROM t";
        var text = Csv(CsvFields(26, statement, app: "", from: "2001:db8::5:5432"));

        var r = Parse(PgLogFormat.Csv, text, out var malformed).Single();

        Assert.Equal(0, malformed);
        Assert.Equal(statement, r.Message);
        Assert.Equal("", r.ApplicationName);
        Assert.Equal("2001:db8::5", r.RemoteHost);
        Assert.Equal("5432", r.RemotePort);
    }

    [Fact]
    public void Csvlog_keeps_a_one_and_a_half_megabyte_statement_whole()
    {
        var big = "statement: CREATE VIEW v AS SELECT '" + new string('x', 1_500_000) + "'";
        var r = Parse(PgLogFormat.Csv, Csv(CsvFields(26, big)), out _).Single();

        Assert.Equal(big.Length, r.Message.Length);
    }

    [Fact]
    public void A_csvlog_record_cut_by_the_end_of_the_file_is_malformed()
    {
        var text = Csv(CsvFields(26, "statement: CREATE TABLE a (b int)"));
        var cut = text[..(text.Length / 2)] + "\"\nmore";

        Parse(PgLogFormat.Csv, cut, out var malformed);

        Assert.Equal(1, malformed);
    }

    [Fact]
    public void Jsonlog_reads_a_record_and_leaves_an_absent_application_name_empty()
    {
        var text = string.Join('\n',
            """{"timestamp":"2026-10-22 06:10:01.250 UTC","user":"alice","dbname":"appdb","pid":7642,"remote_host":"192.0.2.10","remote_port":54170,"session_id":"6712a.1b","error_severity":"FATAL","state_code":"28P01","message":"password authentication failed for user \"alice\"","detail":"Connection matched file \"/etc/postgresql/16/main/pg_hba.conf\" line 120: \"host all all 192.0.2.0/24 scram-sha-256\"","backend_type":"client backend"}""",
            "{not json",
            "");

        var records = Parse(PgLogFormat.Json, text, out var malformed);

        var r = records.Single();
        Assert.Equal(1, malformed);
        Assert.Equal(T0 + 250_000, r.TsMicros);
        Assert.Equal("54170", r.RemotePort);
        Assert.Equal("28P01", r.SqlState);
        Assert.Equal("", r.ApplicationName);
        Assert.Equal(PgRecordKind.Fatal, r.Kind);
        Assert.StartsWith("Connection matched file", r.Detail);
    }

    [Theory]
    [InlineData("connection authenticated: identity=\"alice\" method=scram-sha-256 (/etc/postgresql/17/main/pg_hba.conf:120)", PgRecordKind.ConnectionAuthenticated)]
    [InlineData("replication connection authorized: user=repl application_name=walreceiver", PgRecordKind.ConnectionAuthorized)]
    [InlineData("AUDIT: SESSION,1,1,READ,SELECT,,,SELECT 1,<not logged>", PgRecordKind.Audit)]
    [InlineData("duration: 1.234 ms  statement: SELECT 1", PgRecordKind.Other)]
    [InlineData("execute: not a prepared statement", PgRecordKind.Other)]
    public void Kinds_come_from_the_level_and_the_start_of_the_message(string message, PgRecordKind kind)
    {
        Assert.Equal(kind, PgRecordKinds.Of("LOG", message));
    }

    [Fact]
    public void A_fatal_or_panic_is_always_fatal_and_other_levels_are_other()
    {
        Assert.Equal(PgRecordKind.Fatal, PgRecordKinds.Of("PANIC", "could not write to file"));
        Assert.Equal(PgRecordKind.Other, PgRecordKinds.Of("ERROR", "statement: looks like a statement"));
    }

    [Fact]
    public void Statement_text_drops_the_prefix_of_both_forms()
    {
        Assert.Equal("CREATE TABLE t (a int)", PgRecordKinds.StatementText("statement: CREATE TABLE t (a int)"));
        Assert.Equal("ALTER TABLE t ADD b int", PgRecordKinds.StatementText("execute S_1: ALTER TABLE t ADD b int"));
        Assert.Equal("CREATE TABLE x (a int)", PgRecordKinds.StatementText("execute <unnamed>: CREATE TABLE x (a int)"));
    }

    [Fact]
    public void A_message_in_another_language_is_counted_as_other()
    {
        // lc_messages = 'de_DE': "Verbindung autorisiert" is PostgreSQL's German "connection authorized".
        var r = Stderr("2026-10-22 06:10:01 UTC:192.0.2.10(1):a@d:[1]:LOG:  Verbindung autorisiert: Benutzer=a Datenbank=d").Single();

        Assert.Equal(PgRecordKind.Other, r.Kind);
        Assert.Equal("Verbindung autorisiert: Benutzer=a Datenbank=d", r.Message);
    }
}
