using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Trailox.Agent.Config;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// Azure's own line for a sign-in with a Microsoft Entra token (<see cref="PgEntraLine"/>), in the shapes measured on
/// Azure Database for PostgreSQL flexible server 17: it ships as a row whose user is the role it names, from both of
/// Azure's sources, and a copy of it written by anyone else does not.
/// </summary>
public sealed class PgEntraLineTests : IDisposable
{
    private const string GroupOid = "0f1e2d3c-4b5a-4968-8776-a5b4c3d2e1f0";
    private const string PersonOid = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    private const string AppId = "9e8d7c6b-5a49-4382-a716-f5e4d3c2b1a0";
    private const string ServiceOid = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e";
    private const string Upn = "dana@contoso.example";

    private static readonly string GroupSignIn = $"Microsoft Entra ID connection authorized: role=finance-readers UPN={Upn} "
        + $"role_oid={GroupOid}, token_oid={PersonOid}, unique_name={Upn}";

    private static readonly string OwnSignIn = $"Microsoft Entra ID connection authorized: role={Upn} UPN={Upn} "
        + $"role_oid={PersonOid}, token_oid={PersonOid}, unique_name={Upn}";

    private static readonly string ServiceSignIn = $"Microsoft Entra ID connection authorized: role=analytics-app appid={AppId} oid={ServiceOid}";

    private static readonly string NotAMember = $"Microsoft Entra principal with oid \"{PersonOid}\" isn't a member of the provided Microsoft Entra group.";

    private static readonly DateTime Later = new(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Directory.CreateTempSubdirectory("pg-entra").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static long Micros(string utc) =>
        (DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    private static string S(JsonElement row, string column) =>
        row.GetProperty(column).ValueKind == JsonValueKind.Null ? "<null>" : row.GetProperty(column).ToString();

    private static JsonElement Counts(List<JsonElement> rows) =>
        JsonDocument.Parse(rows.Single(r => S(r, "level") == "summary").GetProperty("message").GetString()!).RootElement.Clone();

    private static int Counted(JsonElement counts, string key) =>
        counts.GetProperty("counted").TryGetProperty(key, out var v) ? v.GetInt32() : 0;

    /// <summary>
    /// One stretch of a server's log as Azure writes it (prefix <c>%t-%c-</c>), each record's text and its CONTEXT: a
    /// member signing in under a Microsoft Entra group's role and then under a role of its own, a service principal, a
    /// non-member refused under the group's role, and a signed-in user writing copies of the line itself.
    /// </summary>
    private static readonly (string Line, string Context)[] Traffic =
    {
        ("2026-01-15 17:05:00 UTC-69691e3c.43c79-LOG:  connection received: host=192.0.2.20 port=56118", ""),
        ($"2026-01-15 17:05:01 UTC-69691e3c.43c79-LOG:  {GroupSignIn}", ""),
        ("2026-01-15 17:05:01 UTC-69691e3c.43c79-LOG:  connection authenticated: user=\"finance-readers\" method=private (/datadrive/pg/data/pg_hba.conf:29)", ""),
        ("2026-01-15 17:05:01 UTC-69691e3c.43c79-LOG:  connection authorized: user=finance-readers database=postgres application_name=reports SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)", ""),
        ("2026-01-15 17:05:01 UTC-69691e3c.43c79-LOG:  disconnection: session time: 0:00:00.771 user=finance-readers database=postgres host=192.0.2.20 port=56118", ""),
        ("2026-01-15 17:05:02 UTC-69691e3e.43c7b-LOG:  connection received: host=192.0.2.20 port=56119", ""),
        ($"2026-01-15 17:05:02 UTC-69691e3e.43c7b-LOG:  {OwnSignIn}", ""),
        ($"2026-01-15 17:05:02 UTC-69691e3e.43c7b-LOG:  connection authorized: user={Upn} database=postgres application_name=reports SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)", ""),
        ("2026-01-15 17:05:04 UTC-69691e40.43c80-LOG:  connection received: host=192.0.2.30 port=40100", ""),
        ($"2026-01-15 17:05:04 UTC-69691e40.43c80-LOG:  {ServiceSignIn}", ""),
        ("2026-01-15 17:05:04 UTC-69691e40.43c80-LOG:  connection authorized: user=analytics-app database=sales SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)", ""),
        ("2026-01-15 17:05:06 UTC-69691e42.43eb8-LOG:  connection received: host=192.0.2.20 port=55521", ""),
        ($"2026-01-15 17:05:06 UTC-69691e42.43eb8-FATAL:  {NotAMember}", ""),
        ("2026-01-15 17:05:08 UTC-69691e44.43ec0-LOG:  connection received: host=192.0.2.40 port=50200", ""),
        ("2026-01-15 17:05:08 UTC-69691e44.43ec0-LOG:  connection authorized: user=app_user database=postgres application_name=psql SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)", ""),
        ($"2026-01-15 17:05:09 UTC-69691e44.43ec0-LOG:  {GroupSignIn}", "PL/pgSQL function inline_code_block line 1 at RAISE"),
        ($"2026-01-15 17:05:10 UTC-69691e44.43ec0-LOG:  {OwnSignIn}", ""),
        ("2026-01-15 17:05:30 UTC-69691e44.43ec0-LOG:  disconnection: session time: 0:00:22.001 user=app_user database=postgres host=192.0.2.40 port=50200", ""),
        ("2026-01-15 17:06:30 UTC-69691e44.43ec1-LOG:  checkpoint starting: time", ""),
    };

    private static IEnumerable<PgAzureLine.Field> ContextOf(string context) =>
        context.Length == 0 ? Array.Empty<PgAzureLine.Field>() : new[] { new PgAzureLine.Field("context", context) };

    /// <summary>The same records as Log Analytics keeps them (<c>Message</c>, <c>Context</c>), each stamped with its own time.</summary>
    private static List<AzureLogRow> AsRows() => Traffic.Select((t, i) => new AzureLogRow(
        (DateTime.SpecifyKind(DateTime.Parse(t.Line[..19], CultureInfo.InvariantCulture), DateTimeKind.Utc).Ticks + i),
        $"00000000-0000-1000-8000-{i:x12}", t.Line, ContextOf(t.Context).ToList())).ToList();

    /// <summary>The same records as one hourly file of the download: each its text and fields as JSON string content.</summary>
    private static byte[] AsFile() =>
        Encoding.UTF8.GetBytes(string.Concat(Traffic.Select(t => PgAzureLine.Join(t.Line, ContextOf(t.Context)) + "\n")));

    private static EndpointConfig Endpoint(string source) => new()
    {
        Alias = "orders",
        Engine = "postgres",
        Host = "orders.postgres.database.azure.com",
        Port = 5432,
        Username = "monitor",
        StoreRawQueryText = true,
        Options = new Dictionary<string, string>
        {
            ["log_source"] = source,
            ["azure_subscription"] = "00000000-0000-0000-0000-000000000000",
            ["azure_resource_group"] = "rg-databases",
            ["azure_server"] = "orders",
        },
    };

    private static async Task<List<JsonElement>> WindowAsync(PgSource source, string from, string to)
    {
        var task = new AgentTask { ChunkId = "c1", EndpointId = 1, Stream = ProtocolInfo.Streams.PgLog, StartMicros = Micros(from), EndMicros = Micros(to) };
        await using var stream = (await source.OpenAsync(task, CancellationToken.None))!;
        using var text = new StreamReader(stream.Body);
        return (await text.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    private static PgSource Source(string logSource) => logSource == PostgresEngine.LogSourceAzureFiles
        ? new PgSource(Endpoint(logSource), utcNow: () => Later, azure: new OneFile(AsFile()))
        : new PgSource(Endpoint(logSource), utcNow: () => Later, logAnalytics: new Rows(AsRows()));

    /// <summary>
    /// 🔴 The person behind a group's role: PostgreSQL's own lines name the group's role only, and Azure's line before them
    ///    names the member. It ships whole, its user the role it names, from the download and from Log Analytics alike.
    /// </summary>
    [Theory]
    [InlineData(PostgresEngine.LogSourceAzureFiles)]
    [InlineData(PostgresEngine.LogSourceAzureLogAnalytics)]
    public async Task Azures_entra_line_ships_whole_with_its_role_as_the_user(string logSource)
    {
        var rows = await WindowAsync(Source(logSource), "2026-01-15 17:05:00", "2026-01-15 17:06:00");

        var entra = rows.Where(r => S(r, "message").StartsWith(PgEntraLine.Start, StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { GroupSignIn, OwnSignIn, ServiceSignIn }, entra.Select(r => S(r, "message")));
        var group = entra[0];
        Assert.Equal(("LOG", "finance-readers", "[unknown]", "192.0.2.20", "56118", "69691e3c.43c79", "277625"),
            (S(group, "level"), S(group, "user"), S(group, "database"), S(group, "remote_host"), S(group, "remote_port"), S(group, "session_id"),
                S(group, "pid")));
        Assert.Equal(("<null>", "", "", "", "stderr", "False", "", "[]", "1"),
            (S(group, "application_name"), S(group, "sql_state"), S(group, "detail"), S(group, "command"), S(group, "format"),
                S(group, "truncated"), S(group, "audit_class"), S(group, "objects"), S(group, "event_count")));
        Assert.Equal(Upn, S(entra[1], "user"));
        Assert.Equal(("analytics-app", "192.0.2.30", "40100"), (S(entra[2], "user"), S(entra[2], "remote_host"), S(entra[2], "remote_port")));

        // PostgreSQL's own lines of the group's session name the group's role, not the person.
        Assert.Contains(rows, r => S(r, "session_id") == "69691e3c.43c79" && S(r, "message").StartsWith("connection authorized: user=finance-readers", StringComparison.Ordinal)
            && S(r, "user") == "finance-readers");

        // A non-member under the group's role is refused with only its object id: no user, the id in the text.
        var refused = rows.Single(r => S(r, "level") == "FATAL");
        Assert.Equal((NotAMember, "", "", "192.0.2.20", "55521", "69691e42.43eb8"),
            (S(refused, "message"), S(refused, "user"), S(refused, "database"), S(refused, "remote_host"), S(refused, "remote_port"), S(refused, "session_id")));

        // The copies a signed-in user wrote (from a function, and with no CONTEXT) are forged, never shipped.
        Assert.DoesNotContain(rows, r => S(r, "session_id") == "69691e44.43ec0" && S(r, "message").StartsWith(PgEntraLine.Start, StringComparison.Ordinal));
        var counts = Counts(rows);
        Assert.Equal(2, Counted(counts, "forged"));
        Assert.Equal(1, Counted(counts, "no_user"));
        Assert.Equal(0, Counted(counts, "entra_unverified"));
    }

    /// <summary>The line is a kind of its own only in a log Azure keeps: anywhere else the same text is someone's own.</summary>
    [Theory]
    [InlineData("LOG", "Microsoft Entra ID connection authorized: role=r appid=a oid=o", true, PgRecordKind.EntraAuthorized)]
    [InlineData("LOG", "Microsoft Entra ID connection authorized: role=r appid=a oid=o", false, PgRecordKind.Other)]
    [InlineData("LOG", "[Microsoft Entra] aad_tenant_id is NULL", true, PgRecordKind.Other)]
    [InlineData("WARNING", "Microsoft Entra ID connection authorized: role=r appid=a oid=o", true, PgRecordKind.Other)]
    [InlineData("FATAL", "Microsoft Entra principal with oid \"o\" isn't a member of the provided Microsoft Entra group.", true, PgRecordKind.Fatal)]
    public void Azures_line_is_a_kind_of_its_own_in_azures_log_and_ships(string level, string message, bool azureLog, PgRecordKind kind)
    {
        Assert.Equal(kind, PgRecordKinds.Of(level, message, azureLog));
        Assert.Equal(kind != PgRecordKind.Other, PgRecordKinds.Shipped(kind));
    }

    [Theory]
    [InlineData("Microsoft Entra ID connection authorized: role=finance-readers UPN=a@b role_oid=x, token_oid=y, unique_name=a@b", "finance-readers")]
    [InlineData("Microsoft Entra ID connection authorized: role=dana@contoso.example UPN=dana@contoso.example role_oid=x, token_oid=x, unique_name=x", "dana@contoso.example")]
    [InlineData("Microsoft Entra ID connection authorized: role=analytics app appid=a oid=o", "analytics app")]
    [InlineData("Microsoft Entra ID connection authorized: role= UPN=a role_oid=x", null)]
    [InlineData("Microsoft Entra ID connection authorized: user=x", null)]
    public void The_role_is_the_name_up_to_the_field_after_it(string message, string? role)
    {
        Assert.Equal(role, PgEntraLine.Role(message));
    }

    [Theory]
    [InlineData("finance-readers", false, PgEntraLine.Verdict.Azure)]
    [InlineData("finance-readers", true, PgEntraLine.Verdict.Forged)]
    [InlineData("app_user", false, PgEntraLine.Verdict.Forged)]
    [InlineData("", false, PgEntraLine.Verdict.Unverified)]
    [InlineData(PgSessionMap.Unknown, false, PgEntraLine.Verdict.Unverified)]
    public void A_line_is_azures_when_its_user_is_its_role_and_no_function_wrote_it(string user, bool context, PgEntraLine.Verdict verdict)
    {
        var r = new PgLogRecord { Level = "LOG", Message = GroupSignIn, User = user, HasContext = context };

        Assert.Equal(verdict, PgEntraLine.Of(r));
    }

    private async Task<List<JsonElement>> ReadAsync(string prefix, string from, string to, IEnumerable<string> lines, bool azureFile = true)
    {
        File.WriteAllLines(Path.Combine(_dir, "postgresql-2026-01-15_100000.log"), lines);
        var directory = new PgLogDirectory(_dir);
        var format = PgLineFormat.Of(prefix);
        var buffer = new ArrayBufferWriter<byte>();
        var reader = new PgWindowReader("db1", Micros(from), Micros(to), true, new RowSink(buffer), prefix: format,
            sessions: format.HasUser ? null : new PgSessionMap(format), lines: directory, azureFile: azureFile);
        await reader.ReadAsync(directory, CancellationToken.None);
        reader.WriteCounts();
        return Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    /// <summary>
    /// A line whose session's start is in no log read (<c>log_connections</c> off, or the log before it gone) cannot be
    /// placed before its session's sign-in: counted, not shipped.
    /// </summary>
    [Fact]
    public async Task A_line_whose_session_start_is_not_found_is_counted_not_shipped()
    {
        var rows = await ReadAsync("%t-%c-", "2026-01-15 11:00:00", "2026-01-15 11:01:00", new[]
        {
            $"2026-01-15 11:00:05 UTC-6968c8b5.600-LOG:  {GroupSignIn}",
            "2026-01-15 11:00:30 UTC-6968c8b5.601-LOG:  checkpoint starting: time",
        });

        Assert.DoesNotContain(rows, r => S(r, "message").StartsWith(PgEntraLine.Start, StringComparison.Ordinal));
        Assert.Equal(1, Counted(Counts(rows), "entra_unverified"));
    }

    private static List<PgLogRecord> Parse(params string[] lines)
    {
        var parser = new PrefixLogParser(PgLineFormat.Of("%t-%c-"), azureFile: true);
        var records = new List<PgLogRecord>();
        foreach (var line in lines)
        {
            parser.Feed(line, records);
        }
        parser.Finish(records);
        return records;
    }

    /// <summary>
    /// 🔴 A session that started before what the window reads is looked back for, and the look-back reads a little past
    ///    the read's start: there it can see the session's sign-in of the same second, which comes after Azure's line.
    ///    Only a sign-in of an earlier second says the session had signed in already: that copy is forged.
    /// </summary>
    [Theory]
    [InlineData("2026-01-15 11:00:05", false)]
    [InlineData("2026-01-15 10:59:59", true)]
    public void A_look_back_places_the_line_by_the_sign_ins_before_the_read(string signedInAt, bool forged)
    {
        var map = new PgSessionMap(PgLineFormat.Of("%t-%c-"));
        var line = Parse($"2026-01-15 11:00:05 UTC-6968c8af.800-LOG:  {GroupSignIn}").Single();
        map.BeginRead();
        Assert.Equal(PgSessionMap.Outcome.SessionUnknown, map.Take(line));
        var range = map.LookBackFor(line, Micros("2026-01-15 11:00:05"));
        Assert.Equal((Micros("2026-01-15 10:59:58"), Micros("2026-01-15 11:00:05")), range);

        Assert.NotNull(range);
        var saved = map.BeginLookBack();
        foreach (var r in Parse(
                     "2026-01-15 10:59:59 UTC-6968c8af.800-LOG:  connection received: host=192.0.2.20 port=56200",
                     $"2026-01-15 {signedInAt[11..]} UTC-6968c8af.800-LOG:  connection authenticated: user=\"finance-readers\" method=private (/datadrive/pg/data/pg_hba.conf:29)",
                     $"2026-01-15 {signedInAt[11..]} UTC-6968c8af.800-LOG:  connection authorized: user=finance-readers database=postgres SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)"))
        {
            map.Take(r);
        }
        map.EndLookBack(saved);
        map.Retake(line);
        map.EndRead();

        Assert.Equal(forged, line.Forged);
        if (!forged)
        {
            Assert.Equal(("finance-readers", "[unknown]", "192.0.2.20", "56200"), (line.User, line.Database, line.RemoteHost, line.RemotePort));
            Assert.Equal(PgEntraLine.Verdict.Azure, PgEntraLine.Of(line));
        }
    }

    /// <summary>
    /// With a prefix that names the user, no session is kept: the line is Azure's when the user its prefix names is the
    /// role it names, and it has no CONTEXT.
    /// </summary>
    [Fact]
    public async Task With_a_user_in_the_prefix_the_line_must_name_that_user()
    {
        var rows = await ReadAsync("%m [%p] %u@%d ", "2026-01-15 11:00:00", "2026-01-15 11:01:00", new[]
        {
            $"2026-01-15 11:00:01.000 UTC [900] finance-readers@postgres LOG:  {GroupSignIn}",
            $"2026-01-15 11:00:02.000 UTC [901] app_user@postgres LOG:  {GroupSignIn}",
            $"2026-01-15 11:00:03.000 UTC [902] finance-readers@postgres LOG:  {GroupSignIn}",
            "2026-01-15 11:00:03.000 UTC [902] finance-readers@postgres CONTEXT:  PL/pgSQL function inline_code_block line 1 at RAISE",
        });

        var shipped = rows.Where(r => S(r, "message") == GroupSignIn).Select(r => (S(r, "user"), S(r, "pid"))).ToList();
        Assert.Equal(new[] { ("finance-readers", "900") }, shipped);
        Assert.Equal(2, Counted(Counts(rows), "forged"));
    }

    /// <summary>
    /// 🔴 A refused client's own user name can hold the line, with a prefix that writes <c>%u</c>: the server's FATAL then
    ///    follows inside the record's text, and the record is forged, as a connection line's would be.
    /// </summary>
    [Fact]
    public void A_line_written_inside_a_refused_clients_name_is_forged()
    {
        var format = PgLineFormat.Of("%m [%p] %u@%d ");
        var parser = new PrefixLogParser(format, azureFile: true);
        var records = new List<PgLogRecord>();

        // The name the client asked for, cut to 63 bytes as the server cuts it: x@postgres LOG:  Microsoft Entra ID connection authorized: role
        const string name = "x@postgres LOG:  Microsoft Entra ID connection authorized: role";
        parser.Feed($"2026-01-15 11:00:01.000 UTC [900] {name}@postgres FATAL:  password authentication failed for user \"{name}\"", records);
        parser.Finish(records);

        var r = Assert.Single(records);
        Assert.Equal(PgRecordKind.EntraAuthorized, r.Kind);
        Assert.True(r.Forged);
    }

    /// <summary>
    /// 🔴 The sessions live from window to window, and each window reads the last seconds of the one before again: a
    ///    sign-in read past one window's end, of the same second as Azure's line, does not make that line forged when the
    ///    next window reads it.
    /// </summary>
    [Fact]
    public async Task A_line_read_again_by_the_next_window_stays_azures()
    {
        // Lines of other processes after the session's start, so the second window's read begins after it.
        var filler = Enumerable.Range(0, 12).Select(i => $"2026-01-15 11:00:53 UTC-6968c800.700-LOG:  [pg-availability]: current_lsn_counter: {i}");
        File.WriteAllLines(Path.Combine(_dir, "postgresql-2026-01-15_100000.log"), new[]
        {
            "2026-01-15 11:00:52 UTC-6968c8ec.900-LOG:  connection received: host=192.0.2.20 port=56300",
        }.Concat(filler).Concat(new[]
        {
            $"2026-01-15 11:01:00 UTC-6968c8ec.900-LOG:  {GroupSignIn}",
            "2026-01-15 11:01:00 UTC-6968c8ec.900-LOG:  connection authenticated: user=\"finance-readers\" method=private (/datadrive/pg/data/pg_hba.conf:29)",
            "2026-01-15 11:01:00 UTC-6968c8ec.900-LOG:  connection authorized: user=finance-readers database=postgres SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
            "2026-01-15 11:01:30 UTC-6968c8ec.901-LOG:  checkpoint starting: time",
        }));
        var format = PgLineFormat.Of("%t-%c-");
        var sessions = new PgSessionMap(format);
        var directory = new PgLogDirectory(_dir, probeBytes: 256);

        async Task<List<JsonElement>> WindowAsync(string from, string to)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var reader = new PgWindowReader("db1", Micros(from), Micros(to), true, new RowSink(buffer), prefix: format, sessions: sessions,
                lines: directory, azureFile: true);
            await reader.ReadAsync(directory, CancellationToken.None);
            reader.WriteCounts();
            return Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        }

        var first = await WindowAsync("2026-01-15 11:00:00", "2026-01-15 11:01:00");
        var second = await WindowAsync("2026-01-15 11:01:00", "2026-01-15 11:02:00");

        Assert.DoesNotContain(first, r => S(r, "message") == GroupSignIn);
        Assert.Equal("finance-readers", S(second.Single(r => S(r, "message") == GroupSignIn), "user"));
        var counts = Counts(second);
        Assert.Equal(0, Counted(counts, "forged"));
        // The second read began after the session's connection received: the session is the one the first window kept.
        Assert.InRange(counts.GetProperty("out_of_window").GetInt32(), 0, 4);
        Assert.Equal(0, counts.GetProperty("look_backs").GetInt32());
    }

    /// <summary>
    /// Within one read, lines of one second keep their order: a copy written after its session's connection authorized
    /// in the same second is forged. So is a copy more than a minute after the session's start, whose sign-in lines were
    /// never logged.
    /// </summary>
    [Fact]
    public async Task A_copy_in_the_sign_ins_second_or_long_after_the_start_is_forged()
    {
        var rows = await ReadAsync("%t-%c-", "2026-01-15 11:00:00", "2026-01-15 11:05:00", new[]
        {
            "2026-01-15 11:00:05 UTC-6968c8b5.910-LOG:  connection received: host=192.0.2.40 port=50300",
            "2026-01-15 11:00:05 UTC-6968c8b5.910-LOG:  connection authorized: user=app_user database=postgres SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
            $"2026-01-15 11:00:05 UTC-6968c8b5.910-LOG:  {GroupSignIn}",
            "2026-01-15 11:00:05 UTC-6968c8b5.911-LOG:  connection received: host=192.0.2.40 port=50301",
            $"2026-01-15 11:01:30 UTC-6968c8b5.911-LOG:  {GroupSignIn}",
            "2026-01-15 11:04:30 UTC-6968c8b5.912-LOG:  checkpoint starting: time",
        });

        Assert.DoesNotContain(rows, r => S(r, "message") == GroupSignIn);
        Assert.Equal(2, Counted(Counts(rows), "forged"));
    }

    /// <summary>A prefix with a process and no session id (PostgreSQL's default): the line takes its process's session.</summary>
    [Fact]
    public async Task With_a_process_only_prefix_the_line_takes_its_processs_session()
    {
        var rows = await ReadAsync("%m [%p] ", "2026-01-15 11:00:00", "2026-01-15 11:01:00", new[]
        {
            "2026-01-15 11:00:01.100 UTC [920] LOG:  connection received: host=192.0.2.20 port=56400",
            $"2026-01-15 11:00:01.400 UTC [920] LOG:  {GroupSignIn}",
            "2026-01-15 11:00:01.410 UTC [920] LOG:  connection authorized: user=finance-readers database=postgres SSL enabled (protocol=TLSv1.3, cipher=TLS_AES_256_GCM_SHA384, bits=256)",
            $"2026-01-15 11:00:09.000 UTC [920] LOG:  {OwnSignIn}",
            "2026-01-15 11:00:30.000 UTC [921] LOG:  checkpoint starting: time",
        });

        var entra = rows.Where(r => S(r, "message").StartsWith(PgEntraLine.Start, StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { (GroupSignIn, "finance-readers", "192.0.2.20", "56400") },
            entra.Select(r => (S(r, "message"), S(r, "user"), S(r, "remote_host"), S(r, "remote_port"))));
        Assert.Equal(1, Counted(Counts(rows), "forged"));
    }

    /// <summary>Outside a log Azure keeps (a log directory, RDS) the text is no one's sign-in: counted as any other line.</summary>
    [Fact]
    public async Task Outside_azures_log_the_line_is_counted_as_any_other()
    {
        var rows = await ReadAsync("%t-%c-", "2026-01-15 11:00:00", "2026-01-15 11:01:00", new[]
        {
            "2026-01-15 11:00:05 UTC-6968c8b5.930-LOG:  connection received: host=192.0.2.20 port=56500",
            $"2026-01-15 11:00:05 UTC-6968c8b5.930-LOG:  {GroupSignIn}",
        }, azureFile: false);

        Assert.DoesNotContain(rows, r => S(r, "message") == GroupSignIn);
        var counts = Counts(rows);
        Assert.Equal((1, 0, 0), (Counted(counts, "other"), Counted(counts, "forged"), Counted(counts, "entra_unverified")));
    }

    /// <summary>One hourly file of the download, read whole.</summary>
    private sealed class OneFile : IAzureLogFiles
    {
        private readonly byte[] _content;

        public OneFile(byte[] content) => _content = content;

        public Task<IReadOnlyList<AzureLogFile>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AzureLogFile>>(
            new[] { new AzureLogFile("postgresql_2026_01_15_17_00_00.log", Micros("2026-01-15 18:00:00"), _content.Length, "https://logs.example/f") });

        public Task<byte[]> ReadAsync(AzureLogFile file, long offset, int count, CancellationToken ct) =>
            Task.FromResult(offset >= _content.Length ? Array.Empty<byte>() : _content.AsSpan((int)offset, (int)Math.Min(count, _content.Length - offset)).ToArray());
    }

    /// <summary>Log Analytics' rows of the server, in order of time then id.</summary>
    private sealed class Rows : IAzureLogQuery
    {
        private readonly List<AzureLogRow> _rows;

        public Rows(List<AzureLogRow> rows) => _rows = rows;

        public Task<AzureLogPage> RowsAsync(AzureLogTarget target, long fromMicros, long toMicros, AzureLogPosition? after, int max, CancellationToken ct)
        {
            var rows = _rows.Where(r => r.Micros >= fromMicros && r.Micros < toMicros)
                .Where(r => after is not { } p || r.Ticks > p.Ticks || (r.Ticks == p.Ticks && string.CompareOrdinal(r.ItemId, p.ItemId) > 0))
                .OrderBy(r => r.Ticks).ThenBy(r => r.ItemId, StringComparer.Ordinal).Take(max).ToList();
            return Task.FromResult(new AzureLogPage(rows, rows.Sum(r => r.Message.Length), Partial: false));
        }

        public Task<bool> AnyFromAsync(AzureLogTarget target, long micros, CancellationToken ct) => Task.FromResult(_rows.Any(r => r.Micros >= micros));

        public Task<IReadOnlyList<AzureLogTableRows>> TablesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AzureLogTableRows>>(
            new[] { new AzureLogTableRows(AzureLogTables.ResourceSpecific, "aaaaaaaa-0000-0000-0000-000000000001", _rows.Count, _rows.Max(r => r.Micros)) });

        public Task<long?> OldestMicrosAsync(AzureLogTarget target, CancellationToken ct) => Task.FromResult<long?>(_rows.Min(r => r.Micros));
    }
}
