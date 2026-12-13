using System.Text;
using System.Text.Json;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// A statement leaves the customer's network only as its shape: every value a person typed is <c>?</c>. Each value in
/// these texts is made of <see cref="V"/>, which occurs nowhere else, so "no value" is one check.
/// </summary>
public class PgStatementShapeTests
{
    private const string V = "Ж";

    private static void NoValue(string? shape) => Assert.DoesNotContain(V, shape ?? "", StringComparison.Ordinal);

    // ------------------------------------------------------------------ kinds ----

    [Theory]
    [InlineData("COPY (SELECT id FROM customers WHERE last_name = 'Ж-1') TO STDOUT", "COPY (SELECT id FROM customers WHERE last_name = ?) TO STDOUT")]
    [InlineData("DO $$ BEGIN PERFORM 1 FROM customers WHERE last_name = 'Ж-2'; END $$", "DO ?")]
    [InlineData("CREATE VIEW v AS SELECT id FROM customers WHERE last_name = 'Ж-3'", "CREATE VIEW v AS SELECT id FROM customers WHERE last_name = ?")]
    [InlineData("COMMENT ON TABLE customers IS 'Ж-4'", "COMMENT ON TABLE customers IS ?")]
    [InlineData("ALTER TABLE customers ALTER COLUMN last_name SET DEFAULT 'Ж-5'", "ALTER TABLE customers ALTER COLUMN last_name SET DEFAULT ?")]
    [InlineData("CREATE FUNCTION f() RETURNS text AS $f$ SELECT 'Ж-6' $f$ LANGUAGE sql", "CREATE FUNCTION f() RETURNS text AS ? LANGUAGE sql")]
    [InlineData("NOTIFY ch, 'Ж-7'", "NOTIFY ch, ?")]
    [InlineData("ALTER ROLE clerk PASSWORD 'Ж-8'", "ALTER ROLE clerk PASSWORD ?")]
    [InlineData("DECLARE cur1 CURSOR FOR SELECT id, last_name FROM customers WHERE last_name = 'Ж-9'",
        "DECLARE cur1 CURSOR FOR SELECT id, last_name FROM customers WHERE last_name = ?")]
    [InlineData("CREATE TABLE t2 AS SELECT id FROM customers WHERE last_name = 'Ж-10'", "CREATE TABLE t2 AS SELECT id FROM customers WHERE last_name = ?")]
    [InlineData("SELECT id INTO t3 FROM customers WHERE last_name = 'Ж-11'", "SELECT id INTO t3 FROM customers WHERE last_name = ?")]
    [InlineData("CREATE MATERIALIZED VIEW mv AS SELECT id FROM customers WHERE last_name = 'Ж-12'",
        "CREATE MATERIALIZED VIEW mv AS SELECT id FROM customers WHERE last_name = ?")]
    [InlineData("EXPLAIN ANALYZE SELECT id FROM customers WHERE last_name = 'Ж-13'", "EXPLAIN ANALYZE SELECT id FROM customers WHERE last_name = ?")]
    [InlineData("CALL proc('Ж-14', 42)", "CALL proc(?)")]
    [InlineData("SET application_name = 'Ж-15'", "SET application_name = ?")]
    [InlineData("SET app.tenant = Ж", "SET app.tenant = ?")]
    [InlineData("SET app.tenant TO Ж1, Ж2", "SET app.tenant TO ?")]
    [InlineData("SELECT id FROM customers WHERE last_name = $1 AND ssn = 'Ж' AND id IN ($2, $3)",
        "SELECT id FROM customers WHERE last_name = $1 AND ssn = ? AND id IN ($2, $3)")]
    [InlineData("INSERT INTO customers (name, note) VALUES ('Ж', 'Ж'), ('Ж', 'Ж')", "INSERT INTO customers (name, note) VALUES (?)")]
    [InlineData("PREPARE add_customer (text) AS INSERT INTO customers (name, note) VALUES ($1, 'Ж')",
        "PREPARE add_customer (text) AS INSERT INTO customers (name, note) VALUES ($1, ?)")]
    [InlineData("EXECUTE add_customer('Ж', 4111)", "EXECUTE add_customer(?)")]
    [InlineData("SET TIME ZONE Ж", "SET TIME ZONE ?")]
    [InlineData("SET SESSION TIME ZONE Ж", "SET SESSION TIME ZONE ?")]
    [InlineData("SET LOCAL TIME ZONE Ж", "SET LOCAL TIME ZONE ?")]
    [InlineData("ALTER ROLE clerk SET TIME ZONE Ж", "ALTER ROLE clerk SET TIME ZONE ?")]
    [InlineData("ALTER ROLE clerk IN DATABASE appdb SET TIME ZONE Ж", "ALTER ROLE clerk IN DATABASE appdb SET TIME ZONE ?")]
    [InlineData("ALTER DATABASE appdb SET TIME ZONE Ж", "ALTER DATABASE appdb SET TIME ZONE ?")]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql SET TIME ZONE Ж AS $$ SELECT 1 $$", "CREATE FUNCTION f() RETURNS int LANGUAGE sql SET TIME ZONE ?")]
    [InlineData("SET TIME ZONE \"Ж/Zone\"", "SET TIME ZONE ?")]
    public void Each_statement_kind_keeps_no_typed_value(string sql, string shape)
    {
        Assert.Equal(shape, PgStatementShape.Of(sql));
        Assert.Equal(shape, PgStatementShape.Read(sql, cut: false));
    }

    // ---------------------------------------------------------------- strings ----

    [Theory]
    [InlineData("'Ж'")]
    [InlineData("'Ж''Ж'")]
    [InlineData("E'Ж\\'Ж'")]
    [InlineData("e'Ж\\\\'")]
    [InlineData("U&'Ж\\0061'")]
    [InlineData("$$Ж$$")]
    [InlineData("$tag$Ж$tag$")]
    [InlineData("$Tag$Ж $tag$ Ж$Tag$")]
    [InlineData("$a$ $$Ж$$ Ж $a$")]
    [InlineData("B'Ж'")]
    [InlineData("X'Ж'")]
    [InlineData("N'Ж'")]
    [InlineData("$é$Ж$é$")]
    [InlineData("$€$Ж$€$")]
    [InlineData("$a\u00A0b$Ж$a\u00A0b$")]
    [InlineData("$e\u0301$Ж$e\u0301$")]
    [InlineData("$\uD83D\uDE00$Ж$\uD83D\uDE00$")]
    [InlineData("$_1$Ж$_1$")]
    public void Every_string_form_is_one_mark(string literal)
    {
        var shape = PgStatementShape.Read($"SELECT {literal}, a FROM t", cut: false);

        NoValue(shape);
        Assert.NotNull(shape);
        Assert.EndsWith(", a FROM t", shape, StringComparison.Ordinal);
    }

    /// <summary>A string continued after a line break keeps its first part's kind: after an E string, a backslash escapes.</summary>
    [Theory]
    [InlineData("SELECT 'Ж'\n'Ж' FROM t")]
    [InlineData("SELECT 'Ж'\r'Ж' FROM t")]
    [InlineData("SELECT 'Ж'\r\n'Ж' FROM t")]
    [InlineData("SELECT E'Ж'\n'Ж\\' Ж' FROM t")]
    [InlineData("SELECT E'Ж'\r'Ж\\' Ж' FROM t")]
    [InlineData("SELECT 'Ж' -- Ж\n'Ж' FROM t")]
    public void A_string_continued_on_the_next_line_keeps_no_value(string sql)
    {
        NoValue(PgStatementShape.Of(sql));
        NoValue(PgStatementShape.Read(sql, cut: false));
    }

    // ------------------------------------------------------------------ names ----

    /// <summary>
    /// PostgreSQL reads every character outside ASCII as a letter of a name: <c>x€E</c> is one name, and the string after
    /// it a plain one, whose backslash may end it early.
    /// </summary>
    [Theory]
    [InlineData("SELECT x€E'a\\', 'Ж here'")]
    [InlineData("SELECT a\u00A0E'a\\', 'Ж'")]
    [InlineData("SELECT a\u2028E'a\\', 'Ж'")]
    [InlineData("SELECT a\u0085E'a\\', 'Ж'")]
    [InlineData("SELECT \uD83D\uDE00E'a\\', 'Ж'")]
    public void A_name_with_a_character_outside_ascii_is_one_name(string sql)
    {
        NoValue(PgStatementShape.Of(sql));
        NoValue(PgStatementShape.Read(sql, cut: false));
    }

    [Fact]
    public void A_name_with_a_character_outside_ascii_stays_a_name()
    {
        Assert.Equal("SELECT café, x€y, \"Ünïcödé\" FROM tæble WHERE a = ?", PgStatementShape.Of("SELECT café, x€y, \"Ünïcödé\" FROM tæble WHERE a = 'Ж'"));
    }

    // ---------------------------------------------------------------- numbers ----

    /// <summary>PostgreSQL 16 reads <c>1_000</c>, <c>0x1F</c>, <c>0x_DEAD</c> and <c>1e1_0</c> as one number each.</summary>
    [Theory]
    [InlineData("1_000")]
    [InlineData("1_000.5")]
    [InlineData("0x1F")]
    [InlineData("0xDEADBEEF")]
    [InlineData("0XFACE")]
    [InlineData("0x_DEAD_BEEF")]
    [InlineData("0b1010")]
    [InlineData("0o17")]
    [InlineData("1.5e1_0")]
    [InlineData("1e1_0")]
    [InlineData("123_45_6789")]
    public void A_number_in_any_form_is_one_mark(string number)
    {
        Assert.Equal("SELECT a FROM t WHERE b = ?", PgStatementShape.Of($"SELECT a FROM t WHERE b = {number}"));
    }

    /// <summary>
    /// PostgreSQL 13 and 14 read a number with a name glued to it as a number and a name, and the string after the name as
    /// a plain one: a backslash in it, or a <c>$</c> after it, ends the shape.
    /// </summary>
    [Theory]
    [InlineData("CREATE DATABASE d CONNECTION LIMIT 5_E'a\\' lc_collate 'Ж'", "CREATE DATABASE d CONNECTION LIMIT ??")]
    [InlineData("SELECT 0x1$$ FROM t WHERE name = $$Ж$$", "SELECT ?")]
    [InlineData("CREATE DATABASE d CONNECTION LIMIT 1_$$a 'x $$ Ж'", "CREATE DATABASE d CONNECTION LIMIT ?")]
    [InlineData("SELECT 1_e5E'a\\', 'Ж'", "SELECT ??")]
    [InlineData("SELECT 0x1U&'a\\' Ж' FROM t", "SELECT ?&?")]
    public void A_number_with_a_name_glued_to_it_keeps_no_value(string sql, string shape)
    {
        Assert.Equal(shape, PgStatementShape.Of(sql));
        NoValue(PgStatementShape.Read(sql, cut: false));
    }

    /// <summary>13 and 14 read a run of letters glued to a number as a word: minified text keeps its keywords.</summary>
    [Theory]
    [InlineData("SELECT a FROM t WHERE a=1AND b=2", "SELECT a FROM t WHERE a=?AND b=?")]
    [InlineData("SELECT a FROM t WHERE a=0OR b=1e5AND c=1.5ORDER BY 1", "SELECT a FROM t WHERE a=?OR b=?AND c=?ORDER BY ?")]
    [InlineData("SELECT 1$$Ж$$", "SELECT ??")]
    public void A_run_of_letters_glued_to_a_number_stays_a_word(string sql, string shape)
    {
        Assert.Equal(shape, PgStatementShape.Of(sql));
    }

    // --------------------------------------------------------------- comments ----

    [Theory]
    [InlineData("SELECT a -- Ж\nFROM t", "SELECT a FROM t")]
    [InlineData("SELECT a -- Ж\rFROM t WHERE b = 'Ж'", "SELECT a FROM t WHERE b = ?")]
    [InlineData("SELECT a /* Ж */ FROM t", "SELECT a FROM t")]
    [InlineData("SELECT a /* Ж /* Ж */ Ж */ FROM t", "SELECT a FROM t")]
    [InlineData("SELECT a /* it's Ж */ FROM t", "SELECT a FROM t")]
    [InlineData("SELECT a /* $$ Ж */ FROM t", "SELECT a FROM t")]
    public void No_comment_leaves(string sql, string shape)
    {
        Assert.Equal(shape, PgStatementShape.Read(sql, cut: false));
    }

    // ------------------------------------------------------------------- cuts ----

    /// <summary>A text cut at its tail is read as PostgreSQL read it up to the cut; where the cut leaves a string open, the shape ends with ?.</summary>
    [Theory]
    [InlineData("SELECT a FROM t WHERE last_name = 'Ж", "SELECT a FROM t WHERE last_name = ?")]
    [InlineData("DO $$ BEGIN PERFORM 1 FROM t WHERE last_name = 'Ж", "DO ?")]
    [InlineData("CREATE FUNCTION f() RETURNS text AS $body$ SELECT 'Ж' $bod", "CREATE FUNCTION f() RETURNS text AS ?")]
    [InlineData("SELECT a FROM t WHERE b = E'Ж\\", "SELECT a FROM t WHERE b = ?")]
    [InlineData("CREATE FUNCTION f() RETURNS text AS $bo", "CREATE FUNCTION f() RETURNS text AS ?")]
    [InlineData("SELECT a, $", "SELECT a, ?")]
    [InlineData("SELECT a FROM t /* note about Ж", "SELECT a FROM t")]
    [InlineData("SELECT a FROM t -- note about Ж", "SELECT a FROM t")]
    [InlineData("SELECT \"pat", "SELECT \"pat")]
    [InlineData("SELECT a FROM t WHERE b = 1_0", "SELECT a FROM t WHERE b = ?")]
    [InlineData("SELECT a FROM t WHERE b = 'Ж''", "SELECT a FROM t WHERE b = ?")]
    public void A_cut_text_ends_its_shape_where_the_cut_leaves_it_open(string sql, string shape)
    {
        Assert.Equal(shape, PgStatementShape.Read(sql, cut: true));
    }

    [Fact]
    public void A_string_with_two_possible_ends_ends_the_shape_cut_or_not()
    {
        Assert.Equal("SELECT ?", PgStatementShape.Read("SELECT 'C:\\', 'Ж'", cut: false));
        Assert.Equal("SELECT ?", PgStatementShape.Read("SELECT 'C:\\', 'Ж'", cut: true));
    }

    /// <summary>
    /// What PostgreSQL never accepts in a whole statement shows the text was not read as it was written (a record that
    /// starts inside another one's text): nothing of it is shaped. A cut text may end open; nothing else may.
    /// </summary>
    [Theory]
    [InlineData("SELECT a FROM t WHERE last_name = 'Ж", true)]
    [InlineData("SELECT $$Ж", true)]
    [InlineData("SELECT a FROM t /* Ж", true)]
    [InlineData("SELECT \"pat", true)]
    [InlineData("SELECT a, $", true)]
    [InlineData("SELECT E'Ж\\", true)]
    [InlineData("SELECT 1)", false)]
    [InlineData("ALTER ROLE r) SET app.user = Ж", false)]
    [InlineData("SELECT $abc FROM t", false)]
    [InlineData("SELECT $ FROM t", false)]
    [InlineData("SELECT 1; ) SELECT 'Ж'", false)]
    public void A_text_postgres_would_not_accept_is_unread(string sql, bool readWhenCut)
    {
        Assert.Null(PgStatementShape.Read(sql, cut: false));
        var cut = PgStatementShape.Read(sql, cut: true);
        Assert.Equal(readWhenCut, cut != null);
        NoValue(cut);
    }

    /// <summary>The value after a <c>)</c> no <c>(</c> opened is masked by the setting rule all the same.</summary>
    [Fact]
    public void A_setting_after_a_parenthesis_that_closes_nothing_is_still_masked()
    {
        Assert.Equal("ALTER ROLE r) SET app.user = ?", PgStatementShape.Of("ALTER ROLE r) SET app.user = Ж"));
    }

    // --------------------------------------------------------- what is kept ----

    [Theory]
    [InlineData("GRANT SELECT ON customers TO clerk_role")]
    [InlineData("REVOKE ALL ON customers FROM clerk_role")]
    [InlineData("GRANT admin TO bob WITH ADMIN OPTION")]
    [InlineData("ALTER TABLE customers OWNER TO bob")]
    [InlineData("ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO bob")]
    [InlineData("CREATE ROLE bob LOGIN IN ROLE admin")]
    [InlineData("SET ROLE clerk_role")]
    [InlineData("SET SESSION AUTHORIZATION bob")]
    [InlineData("SELECT * FROM \"My Table\" WHERE \"Col 1\" = $1")]
    [InlineData("DECLARE cur1 CURSOR FOR SELECT id, last_name FROM customers")]
    [InlineData("ALTER TABLE t ALTER COLUMN c SET DATA TYPE timestamp with time zone USING c")]
    [InlineData("CREATE TABLE t (c timestamp with time zone, d time with time zone)")]
    public void What_the_platform_reads_stays(string sql)
    {
        Assert.Equal(sql, PgStatementShape.Read(sql, cut: false));
    }

    [Fact]
    public void A_role_setting_keeps_the_role_and_masks_the_value()
    {
        Assert.Equal("ALTER ROLE bob SET search_path TO ?", PgStatementShape.Of("ALTER ROLE bob SET search_path TO Ж1, Ж2"));
    }

    // ---------------------------------------------------------------- vectors ----

    /// <summary>
    /// 🔴 THE SHAPE OF ORDINARY TEXT DOES NOT MOVE. The shapes were taken from the shaper before PostgreSQL's lexer rules
    ///    went in; the platform groups by them. The platform can run the same file.
    /// </summary>
    [Fact]
    public void The_shape_of_ordinary_text_is_pinned()
    {
        var path = Path.Combine(RepoRoot(), "tests", "Trailox.Agent.Tests", "Fixtures", "postgres-statement-shape-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var vectors = doc.RootElement.EnumerateArray().Select(v => (Text: v.GetProperty("text").GetString()!, Shape: v.GetProperty("shape").GetString()!)).ToList();

        Assert.True(vectors.Count >= 60);
        Assert.All(vectors, v => Assert.Equal(v.Shape, PgStatementShape.Of(v.Text)));
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "trailox-agent.sln")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }
        return dir;
    }

    // --------------------------------------------------------------- prefixes ----

    private static readonly string[] Samples =
    {
        "SELECT a FROM t WHERE b = 'Ж' AND c = E'Ж\\'Ж' AND d = $$Ж$$ AND e = $q$Ж$q$",
        "CREATE FUNCTION f() RETURNS text AS $body$ SELECT 'Ж'; $body$ LANGUAGE sql SET app.k = Ж",
        "SELECT $€$Ж$€$, x€E'a\\', 'Ж' FROM t",
        "CREATE DATABASE d CONNECTION LIMIT 5_E'a\\' lc_collate 'Ж'",
        "SELECT 0x1$$ FROM t WHERE name = $$Ж$$",
        "SELECT a -- Ж\rFROM t WHERE b = 'Ж' /* Ж /* Ж */ Ж */",
        "INSERT INTO t VALUES ('Ж', 'Ж''Ж', U&'Ж' UESCAPE '!'), ('Ж', E'Ж\\\\')",
        "SET TIME ZONE Ж; ALTER ROLE r SET app.x TO Ж, 'Ж'",
        "SELECT 'Ж'\n'Ж', E'Ж'\r'Ж\\' Ж' FROM t",
    };

    [Fact]
    public void Every_prefix_of_a_text_keeps_no_value()
    {
        foreach (var sample in Samples)
        {
            for (var k = 1; k <= sample.Length; k++)
            {
                var prefix = sample[..k];
                NoValue(PgStatementShape.Of(prefix));
                NoValue(PgStatementShape.Read(prefix, cut: true));
                NoValue(PgStatementShape.Read(prefix, cut: false));
            }
        }
    }

    // -------------------------------------------------------------- generated ----

    /// <summary>
    /// Texts built from tokens whose reading by PostgreSQL is known, every value inside a string or a number made of 7s,
    /// joined by every kind of white space and comment: no shape and no prefix's shape keeps a value, and nothing throws.
    /// </summary>
    [Fact]
    public void Generated_texts_keep_no_value()
    {
        var rnd = new Random(20261213);
        string[] words = { "SELECT", "FROM", "WHERE", "a", "tbl", "AND", "x1", "\"na\"\"me\"", "é_col", "col€x", "_u", "a$b", "E", "U", "N",
            "x€E", "SET", "TO", "AS", "IN", "VALUES", "INSERT", "INTO", "e", "B", "X", "ALTER", "CREATE", "TIME", "ZONE" };
        string[] strings = { "'ЖЖ'", "'ЖЖ''ЖЖ'", "E'ЖЖ\\'ЖЖ'", "e'ЖЖ\\\\'", "U&'ЖЖ'", "$$ЖЖ$$", "$t$ЖЖ$t$", "$é$ЖЖ$é$", "$€$ЖЖ$€$",
            "$_1$ЖЖ $$ ЖЖ$_1$", "X'ЖЖ'", "N'ЖЖ'", "B'ЖЖ'", "'ЖЖ\\ЖЖ'", "'ЖЖ -- ЖЖ'", "'ЖЖ /* ЖЖ'", "'ЖЖ $$ ЖЖ'", "$$ЖЖ ' ЖЖ$$",
            "$q$ЖЖ $$ ЖЖ$q$", "'ЖЖ\\'", "E'ЖЖ''ЖЖ'", "$\u0301a$ЖЖ$\u0301a$", "$\uD83D\uDE00$ЖЖ$\uD83D\uDE00$", "'ЖЖ\u00A0ЖЖ'",
            "$a\u00A0b$ЖЖ$a\u00A0b$" };
        string[] numbers = { "7777", "77.77", "77e77", ".7777", "77_77", "0x77", "77.", "0x_77", "7.7e77_77", "0X77", "0o77", "0b77",
            "77_77.77", "0xA77" };
        string[] comments = { "-- ЖЖ\n", "-- ЖЖ ' ЖЖ\r", "/* ЖЖ */", "/* ЖЖ /* ЖЖ */ ЖЖ */", "/* ЖЖ ' ЖЖ */", "--ЖЖ\r\n", "/* ЖЖ $$ */",
            "-- ЖЖ $$\n", "-- ЖЖ $t$\r" };
        string[] puncts = { ",", "(", ")", "=", ";", "||", "::", ".", "*", "<>", "+", "$1", "$2", "[", "]" };
        string[] seps = { " ", " ", " ", " ", "\n", "\t", "\r\n", "  ", "\f", " /* ЖЖ */ ", "\r", "\v" };
        // Texts whose reading by PostgreSQL 13 and 14 is known: every ЖЖ is inside a string.
        string[] blobs = { "x€E'a\\', 'ЖЖ'", "a\u00A0E'a\\', 'ЖЖ'", "1_E'a\\', 'ЖЖ'", "1_$$a 'b $$ ЖЖ'", "0x1$$ FROM tbl WHERE a = $$ЖЖ$$" };
        string Pick(string[] a) => a[rnd.Next(a.Length)];
        static bool Leaks(string? s) => s != null && (s.Contains(V, StringComparison.Ordinal) || s.Contains('7'));

        var text = new StringBuilder();
        for (var n = 0; n < 20_000; n++)
        {
            text.Clear();
            var count = rnd.Next(3, 15);
            for (var k = 0; k < count; k++)
            {
                var r = rnd.Next(100);
                var token = r < 30 ? Pick(words) : r < 55 ? Pick(strings) : r < 65 ? Pick(numbers) : r < 77 ? Pick(comments) : r < 98 ? Pick(puncts) : Pick(blobs);
                text.Append(token).Append(Pick(seps));
            }
            var sql = text.ToString();
            Assert.False(Leaks(PgStatementShape.Of(sql)), sql);
            Assert.False(Leaks(PgStatementShape.Read(sql, cut: false)), sql);
            if (n < 300)
            {
                for (var k = 1; k < sql.Length; k++)
                {
                    Assert.False(Leaks(PgStatementShape.Read(sql[..k], cut: true)), sql[..k]);
                }
            }
        }
    }

    /// <summary>
    /// 🔴 A log that is not UTF-8 (a LATIN1 database) is read with each byte that cannot be decoded as U+FFFD, so two
    ///    different dollar tags (<c>$é$</c>, <c>$è$</c>) can read as one. A tag that holds one is a doubt: the shape stops.
    /// </summary>
    [Theory]
    [InlineData("SELECT $\uFFFD$ a $\uFFFD$ Ж Ж $\uFFFD$ b $\uFFFD$ FROM t", "SELECT ?")]
    [InlineData("SELECT 1 FROM t WHERE a = $x\uFFFD$ a $x\uFFFD$ Ж $x\uFFFD$ b $x\uFFFD$", "SELECT ? FROM t WHERE a = ?")]
    [InlineData("SET app.v = $\uFFFD$ a $\uFFFD$ Ж $\uFFFD$ b $\uFFFD$", "SET app.v = ?")]
    public void A_dollar_tag_holding_a_byte_that_could_not_be_read_stops_the_shape(string sql, string shape)
    {
        Assert.Equal(shape, PgStatementShape.Read(sql, cut: false));
        Assert.Equal(shape, PgStatementShape.Of(sql));
    }

    [Fact]
    public void A_dollar_tag_that_could_be_read_is_one_string()
    {
        Assert.Equal("SELECT ? FROM t", PgStatementShape.Read("SELECT $é$ a $è$ Ж $è$ b $é$ FROM t", cut: false));
    }
}
