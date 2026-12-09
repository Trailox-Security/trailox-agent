using System.Text.Json;
using System.Text.RegularExpressions;
using Trailox.Agent.Config;
using Trailox.Agent.Engines.Databricks;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests;

/// <summary>
/// Agent 1.27.0: the three streams of work on Databricks clusters, and the secret mask that runs on a cell's text before it
/// leaves the workspace.
/// </summary>
public class DbxClusterStreamsTests
{
    private static EndpointConfig Endpoint(bool text = true) => new()
    {
        Alias = "lakehouse", Engine = "databricks", Host = "dbc-12345678-abcd.cloud.databricks.com",
        ClusterName = "0123456789abcdef", Username = "00000000-1111-2222-3333-444444444444", StoreRawQueryText = text,
    };

    private sealed record Vector(string Name, string Input, string Expected);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "trailox-agent.sln")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IReadOnlyList<Vector> Vectors()
    {
        var path = Path.Combine(RepoRoot(), "tests", "Trailox.Agent.Tests", "Fixtures", "databricks-secret-mask-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("vectors").EnumerateArray()
            .Select(v => new Vector(v.GetProperty("name").GetString()!, v.GetProperty("input").GetString()!, v.GetProperty("expected").GetString()!))
            .ToArray();
    }

    /// <summary>The list as the workspace runs it, in .NET regexes: each pattern in order over the whole text.</summary>
    private static string Mask(string text) =>
        DbxSecretMask.SecretPatterns.Aggregate(text, (t, p) => Regex.Replace(t, p.Pattern, p.Replacement));

    public static IEnumerable<object[]> VectorNames() => Vectors().Select(v => new object[] { v.Name });

    /// <summary>
    /// 🔴 ONE TEST PER VECTOR: a pattern changed without its vectors fails here, by the vector's name.
    /// </summary>
    [Theory]
    [MemberData(nameof(VectorNames))]
    public void The_mask_turns_each_vector_into_its_expected_text(string name)
    {
        var vector = Vectors().Single(v => v.Name == name);
        Assert.Equal(vector.Expected, Mask(vector.Input));
    }

    [Fact]
    public void Masking_masked_text_changes_nothing()
    {
        foreach (var vector in Vectors())
        {
            Assert.Equal(vector.Expected, Mask(vector.Expected));
        }
    }

    /// <summary>⚠ No \b and no lookbehind: a \b copied into a Spark literal by hand is a backspace, and lookbehind is where Java and .NET part.</summary>
    [Fact]
    public void The_patterns_avoid_word_boundaries_and_lookbehind()
    {
        foreach (var (name, pattern, _) in DbxSecretMask.SecretPatterns)
        {
            Assert.False(pattern.Contains(@"\b"), name);
            Assert.False(pattern.Contains("(?<"), name);
        }
    }

    /// <summary>
    /// 🔴 A CELL CAN HOLD 200 KB OF BASE64 OR HEX, and the mask runs over every cell on the customer's warehouse. A pattern
    ///    that any position may start with an unbounded run is quadratic there. The limit is generous: a linear pattern
    ///    takes milliseconds.
    /// </summary>
    [Fact]
    public void Every_pattern_finishes_quickly_on_a_200_kb_cell()
    {
        const int size = 200_000;
        var random = new Random(20261208);
        string Cell(string alphabet) => new(Enumerable.Range(0, size).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
        string Repeat(string unit) => string.Concat(Enumerable.Repeat(unit, size / unit.Length));
        var cells = new Dictionary<string, string>
        {
            ["base64"] = Cell("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"),
            ["one run, no slash"] = Cell("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+.-"),
            ["hex"] = Cell("0123456789abcdef"),
            ["url starts"] = string.Concat(Enumerable.Repeat("a://b:", size / 6)),
            ["keywords"] = string.Concat(Enumerable.Repeat("token=\"", size / 7)),
            // Each literal a pattern starts at, repeated: a run that can hold its own literal restarts at every repeat.
            ["eyJ repeated"] = Repeat("eyJ"),
            ["a jwt's first dot, then eyJ repeated"] = "eyJaaaaaaaa." + Repeat("eyJ"),
            ["pem BEGIN line repeated"] = Repeat("-----BEGIN RSA PRIVATE KEY-----"),
            ["AKIA repeated"] = Repeat("AKIA"),
            ["dapi repeated"] = Repeat("dapi"),
            ["AIza repeated"] = Repeat("AIza"),
            ["xoxb- repeated"] = Repeat("xoxb-"),
            ["ghp_ repeated"] = Repeat("ghp_"),
            ["bearer repeated"] = Repeat("bearer "),
            ["urls with a path"] = Repeat("a://b:c/"),
            ["keyword suffixes"] = Repeat("password_"),
            ["sql options, no closing quote"] = Repeat("password '"),
            ["sql options, no closing double quote"] = Repeat("password \""),
            ["arrows, no value"] = Repeat("\"password\" -> "),
        };

        foreach (var (cellName, cell) in cells)
        {
            foreach (var (name, pattern, replacement) in DbxSecretMask.SecretPatterns)
            {
                var regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(5));
                var ex = Record.Exception(() => regex.Replace(cell, replacement));
                Assert.True(ex is null, $"{name} on the {cellName} cell: {ex?.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// 🔴 EVERY PATTERN REACHES SPARK THROUGH Lit(), backslash then quote: a pattern pasted raw would lose its backslashes in
    ///    Spark's literal parser. The first pattern is innermost, so it runs first.
    /// </summary>
    [Fact]
    public void The_mask_embeds_every_pattern_escaped_for_spark_in_order()
    {
        var expr = DbxSecretMask.MaskExpr("x");

        Assert.Equal(DbxSecretMask.SecretPatterns.Length, Regex.Matches(expr, "regexp_replace\\(").Count);
        foreach (var (_, pattern, replacement) in DbxSecretMask.SecretPatterns)
        {
            Assert.Contains(DbxRawSelects.Lit(pattern), expr);
            Assert.Contains(DbxRawSelects.Lit(replacement), expr);
        }
        Assert.StartsWith(string.Concat(Enumerable.Repeat("regexp_replace(", DbxSecretMask.SecretPatterns.Length)) + "x, "
                          + DbxRawSelects.Lit(DbxSecretMask.SecretPatterns[0].Pattern), expr);
    }

    /// <summary>
    /// The audit stream: commands, credentials and the Predictive Optimization principal's rows, in the window. A cell's text
    /// and the response's two texts are sent as their shape, and not at all for a shell cell; every other key of
    /// request_params is sent as recorded.
    /// </summary>
    [Fact]
    public void Cluster_audit_reads_three_kinds_of_row_and_sends_the_shape_of_the_command_and_response_texts()
    {
        var sql = DbxRawSelects.ClusterAudit(Endpoint(), 1000, 2000);
        const string text = "request_params['commandText']";
        const string language = "request_params['commandLanguage']";

        Assert.StartsWith("SELECT * EXCEPT (request_params, response, cmd_shape, cmd_shell), "
                          + "transform_values(request_params, (k, v) -> if(k = 'commandText', if(cmd_shell, '', cmd_shape), v)) AS request_params, "
                          + "named_struct('status_code', response.status_code, "
                          + "'error_message', if(cmd_shell, CAST(NULL AS STRING), " + DbxKeptText.ShapeExpr("response.error_message") + "), "
                          + "'result', if(cmd_shell, CAST(NULL AS STRING), " + DbxKeptText.ShapeExpr("response.result") + ")) AS response "
                          + "FROM (SELECT *, (" + DbxKeptText.IsShellExpr(text, language) + " OR " + DbxKeptText.IPythonEscapeExpr("cmd_shape", language)
                          + ") AS cmd_shell FROM (SELECT *, " + DbxKeptText.ShapeExpr($"COALESCE({text}, '')") + " AS cmd_shape "
                          + "FROM (SELECT * FROM system.access.audit WHERE ", sql);
        Assert.EndsWith(") cluster_rows) shaped_rows) decided_rows", sql);
        // Every text is read through the mask: the shape starts with it.
        Assert.StartsWith("regexp_replace(regexp_replace(regexp_replace(" + DbxSecretMask.MaskExpr("v") + ", ", DbxKeptText.ShapeExpr("v"));
        Assert.Contains("event_time > timestamp_micros(1000L) AND event_time <= timestamp_micros(2000L)", sql);
        Assert.Contains("(service_name IN ('notebook', 'jobs') AND action_name = 'runCommand')", sql);
        Assert.Contains("(service_name = 'unityCatalog' AND action_name IN ('generateTemporaryTableCredential', 'generateTemporaryVolumeCredential'))", sql);
        Assert.Contains("identity_metadata.run_as_display_name = 'Predictive Optimization Service Principal'", sql);
        Assert.Contains("identity_metadata.run_by_display_name = 'Predictive Optimization Service Principal'", sql);
        Assert.DoesNotContain("service_name = 'accounts'", sql);
    }

    // ------------------------------------------------------------------ the kept text ----

    private static IReadOnlyList<(string Name, string Language, string Input, string Expected)> KeptVectors()
    {
        var path = Path.Combine(RepoRoot(), "tests", "Trailox.Agent.Tests", "Fixtures", "databricks-command-kept-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("vectors").EnumerateArray()
            .Select(v => (v.GetProperty("name").GetString()!, v.GetProperty("language").GetString()!,
                v.GetProperty("input").GetString()!, v.GetProperty("expected").GetString()!))
            .ToArray();
    }

    /// <summary>The kept text as the workspace runs it, in .NET regexes: the shell test, then the mask and the shape rule.</summary>
    private static string Kept(string language, string text)
    {
        var lang = language.ToLowerInvariant();
        if (DbxKeptText.ShellLanguages.Contains(lang)
            || Regex.IsMatch(text, DbxKeptText.ShellLinePattern)
            || Regex.IsMatch(text, DbxKeptText.KeptMagicArgumentsPattern)
            || Regex.Matches(text, DbxKeptText.MagicPattern).Any(m => !DbxKeptText.KeptMagics.Contains(m.Groups[1].Value.ToLowerInvariant())))
        {
            return "";
        }
        var t = Regex.Replace(Mask(text), DbxKeptText.EscapePattern, "?");
        t = Regex.Replace(t, DbxKeptText.StringOrCommentPattern, "?");
        t = Regex.Replace(t, DbxKeptText.NumberPattern, "?");
        return !DbxKeptText.NotIPythonLanguages.Contains(lang) && Regex.IsMatch(t, DbxKeptText.IPythonEscapePattern) ? "" : t;
    }

    public static IEnumerable<object[]> KeptVectorNames() => KeptVectors().Select(v => new object[] { v.Name });

    /// <summary>🔴 ONE TEST PER VECTOR: a rule changed without its vectors fails here, by the vector's name.</summary>
    [Theory]
    [MemberData(nameof(KeptVectorNames))]
    public void The_kept_text_of_each_vector_is_its_expected_text(string name)
    {
        var vector = KeptVectors().Single(v => v.Name == name);
        Assert.Equal(vector.Expected, Kept(vector.Language, vector.Input));
    }

    /// <summary>Keeping kept text changes nothing: the shape of a shape is itself.</summary>
    [Fact]
    public void Keeping_kept_text_changes_nothing()
    {
        foreach (var vector in KeptVectors())
        {
            Assert.Equal(vector.Expected, Kept(vector.Language, vector.Expected));
        }
    }

    [Fact]
    public void No_fake_value_survives_the_kept_text()
    {
        foreach (var vector in KeptVectors())
        {
            Assert.DoesNotMatch("(?i)FAKE|E2e|admin|dapi0|ZmFr", vector.Expected);
        }
    }

    /// <summary>
    /// The SQL's three replacements are the ones the tests run, escaped for a Spark literal through Lit(): escapes, then
    /// strings and comments, then numbers. The shell test reads the language and the lines, the rule escaped the same way.
    /// </summary>
    [Fact]
    public void The_kept_text_sql_is_the_tested_rule()
    {
        Assert.Equal("regexp_replace(regexp_replace(regexp_replace(" + DbxSecretMask.MaskExpr("x") + ", "
                     + DbxRawSelects.Lit(DbxKeptText.EscapePattern) + ", '?'), " + DbxRawSelects.Lit(DbxKeptText.StringOrCommentPattern)
                     + ", '?'), " + DbxRawSelects.Lit(DbxKeptText.NumberPattern) + ", '?')", DbxKeptText.ShapeExpr("x"));
        Assert.Equal("(lower(COALESCE(lang, '')) IN ('shell', 'sh', 'bash') "
                     + "OR COALESCE(x, '') RLIKE " + DbxRawSelects.Lit(DbxKeptText.ShellLinePattern) + " "
                     + "OR COALESCE(x, '') RLIKE " + DbxRawSelects.Lit(DbxKeptText.KeptMagicArgumentsPattern) + " "
                     + "OR exists(regexp_extract_all(COALESCE(x, ''), " + DbxRawSelects.Lit(DbxKeptText.MagicPattern) + ", 1), "
                     + "magic -> lower(magic) NOT IN ('run', 'sql', 'python', 'scala', 'r', 'md', 'md-sandbox', 'time', 'timeit', "
                     + "'capture', 'matplotlib', 'load_ext', 'autoreload')))", DbxKeptText.IsShellExpr("x", "lang"));
        Assert.Equal("(lower(COALESCE(lang, '')) NOT IN ('scala', 'r', 'sql') AND s RLIKE " + DbxRawSelects.Lit(DbxKeptText.IPythonEscapePattern) + ")",
            DbxKeptText.IPythonEscapeExpr("s", "lang"));
        foreach (var pattern in ShellPatterns)
        {
            Assert.DoesNotContain(@"\b", pattern);
            Assert.DoesNotContain(@"\s*", pattern);
            Assert.DoesNotContain("(?=", pattern);
            Assert.DoesNotContain("(?!", pattern);
            Assert.DoesNotContain("(?<", pattern);
        }
        // The magic name is the pattern's one group: regexp_extract_all(..., 1) reads it.
        Assert.Equal(2, new Regex(DbxKeptText.MagicPattern).GetGroupNumbers().Length);
        Assert.All(DbxKeptText.KeptMagics, m => Assert.Equal(m.ToLowerInvariant(), m));
        // The indent after a line start holds no character that also starts a line, or a run of them is rescanned from each.
        Assert.EndsWith(@"])[ \t]*", DbxKeptText.LineStartPattern);
    }

    private static readonly string[] ShellPatterns =
        { DbxKeptText.ShellLinePattern, DbxKeptText.MagicPattern, DbxKeptText.KeptMagicArgumentsPattern, DbxKeptText.IPythonEscapePattern };

    /// <summary>
    /// ⚠ A CELL OF 200 KB OF BLANK LINES, BANGS, MAGICS, LINE ENDS OR NAME LISTS: the shell test runs over every cell on
    ///   the customer's warehouse, so it must stay linear.
    /// </summary>
    [Fact]
    public void The_shell_test_finishes_quickly_on_a_200_kb_cell()
    {
        foreach (var unit in new[]
                 {
                     "\n", " \n", "\r", "%s\n", "\t%%ba\n", "x!\n", "%", "\n%", "a, ", "\na =", "a b ",
                     "\f", "\f \t", "\v", "\u0085", "\u2028 ", "\n ", "\n%time ", "\n%run ", "= ", "=\f", "!", " ", "\n ,",
                 })
        {
            var cell = string.Concat(Enumerable.Repeat(unit, 200_000 / unit.Length));
            foreach (var pattern in ShellPatterns)
            {
                var regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(5));
                Assert.Null(Record.Exception(() => regex.Matches(cell).Count));
            }
        }
    }

    /// <summary>
    /// ⚠ A CELL OF 200 KB OF OPENERS WITH NO CLOSE (quotes, triple quotes, block comments, backslashes): the shape runs
    ///   over every cell too, and each of its branches must end in one scan.
    /// </summary>
    [Fact]
    public void The_shape_finishes_quickly_on_a_200_kb_cell()
    {
        var patterns = new[] { DbxKeptText.EscapePattern, DbxKeptText.StringOrCommentPattern, DbxKeptText.NumberPattern };
        foreach (var unit in new[] { "'", "\"", "''", "\"\"", "'''x", "/*", "*/", "#", "-", "/", "\\", "1.", "x", "`", "`'" })
        {
            var cell = "a = " + string.Concat(Enumerable.Repeat(unit, 200_000 / unit.Length));
            foreach (var pattern in patterns)
            {
                var regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(5));
                Assert.Null(Record.Exception(() => regex.Replace(cell, "?")));
            }
        }
    }

    /// <summary>When the customer keeps statement text at home, a cell's text and the response's texts are not sent at all.</summary>
    [Fact]
    public void Cluster_audit_drops_the_command_text_when_the_customer_keeps_text_at_home()
    {
        var sql = DbxRawSelects.ClusterAudit(Endpoint(text: false), 1000, 2000);

        Assert.StartsWith("SELECT * EXCEPT (request_params, response), map_filter(request_params, (k, v) -> k <> 'commandText') AS request_params, "
                          + "named_struct('status_code', response.status_code, 'error_message', CAST(NULL AS STRING), 'result', CAST(NULL AS STRING)) AS response FROM", sql);
        Assert.DoesNotContain("regexp_replace", sql);
    }

    /// <summary>The cluster lineage streams take exactly the rows the statement streams leave out, so no row is sent twice.</summary>
    [Fact]
    public void Cluster_lineage_is_the_rows_without_a_statement()
    {
        Assert.Equal("SELECT * FROM system.access.table_lineage WHERE event_time > timestamp_micros(1L) AND event_time <= timestamp_micros(2L) AND statement_id IS NULL",
            DbxRawSelects.ClusterTableLineage(1, 2));
        Assert.Equal("SELECT * FROM system.access.column_lineage WHERE event_time > timestamp_micros(1L) AND event_time <= timestamp_micros(2L) AND statement_id IS NULL",
            DbxRawSelects.ClusterColumnLineage(1, 2));
        Assert.Equal(DbxRawSelects.TableLineage(1, 2).Replace("IS NOT NULL", "IS NULL"), DbxRawSelects.ClusterTableLineage(1, 2));
        Assert.Equal(DbxRawSelects.ColumnLineage(1, 2).Replace("IS NOT NULL", "IS NULL"), DbxRawSelects.ClusterColumnLineage(1, 2));
    }

    [Theory]
    [InlineData(ProtocolInfo.Streams.ClusterAudit, "FROM system.access.audit")]
    [InlineData(ProtocolInfo.Streams.ClusterLineageTables, "FROM system.access.table_lineage")]
    [InlineData(ProtocolInfo.Streams.ClusterLineageColumns, "FROM system.access.column_lineage")]
    public void Each_cluster_stream_has_its_select_and_nothing_is_joined(string stream, string source)
    {
        var sql = DbxRawSelects.ForTask(Endpoint(), new AgentTask { Stream = stream, StartMicros = 1, EndMicros = 2 });

        Assert.NotNull(sql);
        Assert.Contains(source, sql);
        Assert.DoesNotContain("JOIN", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GROUP BY", sql, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The oldest row the cluster stream uses: the same two filters as its commands and credentials.</summary>
    [Fact]
    public void The_earliest_probe_reads_the_commands_and_credentials()
    {
        Assert.Equal(
            "SELECT COALESCE(min(unix_micros(event_time)), 0) FROM system.access.audit WHERE (service_name IN ('notebook', 'jobs') AND action_name = 'runCommand') "
            + "OR (service_name = 'unityCatalog' AND action_name IN ('generateTemporaryTableCredential', 'generateTemporaryVolumeCredential'))",
            DbxRawSelects.ProbeEarliestCluster);
    }

    /// <summary>The caps carry the oldest cluster row only when there is one, so no other engine's check-in names it.</summary>
    [Fact]
    public void The_earliest_cluster_row_is_sent_only_when_known()
    {
        Assert.DoesNotContain("earliestClusterMicros", JsonSerializer.Serialize(new EndpointCaps(), ProtocolInfo.Json));
        Assert.Contains("\"earliestClusterMicros\":1765000000000000",
            JsonSerializer.Serialize(new EndpointCaps { EarliestClusterMicros = 1765000000000000 }, ProtocolInfo.Json));
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    /// The oldest cluster row is read once a day, not at every probe: the read scans the account's whole audit log. A
    /// failed read keeps the last value, and the next day reads again.
    /// </summary>
    [Fact]
    public async Task The_oldest_cluster_row_is_read_once_a_day_and_a_failure_keeps_the_last_value()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var earliest = new DbxSource.DailyEarliest(clock);
        var reads = 0;
        var answers = new Queue<long>(new long[] { 1765000000000000, 0, 1765100000000000 });
        Task<long> Read()
        {
            reads++;
            return Task.FromResult(answers.Dequeue());
        }

        Assert.Equal(1765000000000000, await earliest.GetAsync(Read));
        clock.Now += TimeSpan.FromHours(23);
        Assert.Equal(1765000000000000, await earliest.GetAsync(Read));
        Assert.Equal(1, reads);

        clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(1765000000000000, await earliest.GetAsync(Read));    // read again; it failed (0)
        clock.Now += DbxSource.DailyEarliest.Every;
        Assert.Equal(1765100000000000, await earliest.GetAsync(Read));
        Assert.Equal(3, reads);
    }
}
