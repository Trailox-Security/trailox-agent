using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Trailox.Agent.Config;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// <c>log_source: azure_files</c>: the server's log files listed through Azure Resource Manager and read in ranges,
/// end to end from the list to the rows of a window.
/// </summary>
public class AzureLogFilesTests
{
    private const string FileName = "postgresql_2026_01_15_10_00_00.log";

    private static long Micros(string utc) =>
        (DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    /// <summary>Serves files as Azure does: a list, and ranges of each file by its link; a link can be made to expire.</summary>
    private sealed class FakeAzure : IAzureLogFiles
    {
        private readonly Dictionary<string, byte[]> _files = new();
        private readonly Dictionary<string, long> _modified = new();
        private int _version = 1;

        public int Lists { get; private set; }
        public int Reads { get; private set; }
        public long BytesRead { get; private set; }
        public bool ExpireNextRead { get; set; }

        public void Add(string name, byte[] content, string? modified = null)
        {
            _files[name] = content;
            _modified[name] = Micros(modified ?? "2026-01-15 11:00:00");
        }

        public Task<IReadOnlyList<AzureLogFile>> ListAsync(CancellationToken ct)
        {
            Lists++;
            IReadOnlyList<AzureLogFile> list = _files.Select(f => new AzureLogFile(f.Key, _modified[f.Key],
                (f.Value.Length + 1023) / 1024 * 1024, $"https://logs.example/{f.Key}?v={_version}")).ToList();
            return Task.FromResult(list);
        }

        public Task<byte[]> ReadAsync(AzureLogFile file, long offset, int count, CancellationToken ct)
        {
            if (ExpireNextRead || !file.Url.EndsWith($"v={_version}", StringComparison.Ordinal))
            {
                ExpireNextRead = false;
                _version++;
                throw new AzureLogFileLinkException("read: its link answered 403");
            }
            Reads++;
            var content = _files[file.Name];
            var bytes = offset >= content.Length ? Array.Empty<byte>() : content.AsSpan((int)offset, (int)Math.Min(count, content.Length - offset)).ToArray();
            BytesRead += bytes.Length;
            return Task.FromResult(bytes);
        }
    }

    private static FakeAzure Fixture()
    {
        var azure = new FakeAzure();
        azure.Add(FileName, File.ReadAllBytes(PgFixtures.AzureDownload));
        return azure;
    }

    private static readonly Func<string, long?> AzureTime = PgLineFormat.Of("%t-%c-").TimeOf;

    /// <summary>One file of these lines, each ended by a newline but (with <paramref name="lastNewline"/> false) the last.</summary>
    private static FakeAzure FileOf(IEnumerable<string> lines, bool lastNewline = true) => FileOf(string.Join('\n', lines) + (lastNewline ? "\n" : ""));

    private static FakeAzure FileOf(string content)
    {
        var azure = new FakeAzure();
        azure.Add(FileName, Encoding.UTF8.GetBytes(content));
        return azure;
    }

    private static AzureLogReader Reader(IAzureLogFiles azure, int chunkBytes = AzureLogReader.ChunkBytes, int maxLineBytes = AzureLogReader.MaxLineBytes) =>
        new(azure, 1000, (_, _) => Task.CompletedTask, probeBytes: 1024, chunkBytes: chunkBytes, maxLineBytes: maxLineBytes);

    private static async Task<List<string>> TextsAsync(AzureLogReader reader, string from, string to, Func<string, long?>? timeOf = null)
    {
        var lines = new List<string>();
        await foreach (var line in reader.LinesAsync(Micros(from), Micros(to), timeOf ?? AzureTime, CancellationToken.None))
        {
            lines.Add(line.Text);
        }
        return lines;
    }

    private static EndpointConfig Endpoint() => new()
    {
        Alias = "orders",
        Engine = "postgres",
        Host = "orders.postgres.database.azure.com",
        Port = 5432,
        Username = "monitor",
        StoreRawQueryText = true,
        Options = new Dictionary<string, string>
        {
            ["log_source"] = "azure_files",
            ["azure_subscription"] = "00000000-0000-0000-0000-000000000000",
            ["azure_resource_group"] = "rg-databases",
            ["azure_server"] = "orders",
        },
    };

    private static async Task<List<JsonElement>> RowsAsync(RowStream stream)
    {
        await using (stream)
        {
            using var text = new StreamReader(stream.Body);
            return (await text.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        }
    }

    private static AgentTask Window(string from, string to) =>
        new() { ChunkId = "c1", EndpointId = 1, Stream = ProtocolInfo.Streams.PgLog, StartMicros = Micros(from), EndMicros = Micros(to) };

    private static string S(JsonElement row, string column) => row.GetProperty(column).ToString();

    /// <summary>🔴 Every row of a window names its user, from the download's sessions.</summary>
    [Fact]
    public async Task A_window_of_the_download_ships_every_row_with_its_user()
    {
        var azure = Fixture();
        var source = new PgSource(Endpoint(), utcNow: () => new DateTime(2026, 1, 20), azure: azure);

        var rows = await RowsAsync((await source.OpenAsync(Window("2026-01-15 10:57:00", "2026-01-15 10:58:00"), CancellationToken.None))!);

        var shipped = rows.Where(r => S(r, "level") != "summary").ToList();
        Assert.NotEmpty(shipped);
        Assert.All(shipped, r => Assert.NotEqual("", S(r, "user")));
        Assert.All(rows, r => Assert.Equal("orders", S(r, "instance")));
        Assert.Contains(shipped, r => S(r, "detail") == "CREATE SCHEMA IF NOT EXISTS shop" && S(r, "user") == "dbadmin");
        var counts = JsonDocument.Parse(S(rows.Single(r => S(r, "level") == "summary"), "message")).RootElement;
        Assert.Equal(1, counts.GetProperty("files").GetInt32());
        Assert.Equal(1, azure.Lists);
    }

    /// <summary>A window inside an hour's file reads its own part of it: the offset is found by halving the file.</summary>
    [Fact]
    public async Task A_window_reads_its_part_of_the_hours_file_not_the_whole_file()
    {
        var azure = Fixture();
        var reader = new AzureLogReader(azure, 1000, probeBytes: 1024);
        var format = PgLineFormat.Of("%t-%c-");
        var lines = new List<string>();

        await foreach (var line in reader.LinesAsync(Micros("2026-01-15 10:58:30"), Micros("2026-01-15 10:58:40"), format.TimeOf, CancellationToken.None))
        {
            lines.Add(line.Text);
        }

        var times = lines.Select(format.TimeOf).OfType<long>().ToList();
        Assert.True(times.First() <= Micros("2026-01-15 10:58:25"));
        Assert.True(times.First() >= Micros("2026-01-15 10:57:00"));
        Assert.True(times.Last() > Micros("2026-01-15 10:58:45"));
        Assert.True(azure.BytesRead < new FileInfo(PgFixtures.AzureDownload).Length);
    }

    [Fact]
    public async Task An_expired_link_is_listed_again_and_the_read_goes_on()
    {
        var azure = Fixture();
        var reader = new AzureLogReader(azure, 1000);
        azure.ExpireNextRead = true;
        var count = 0;

        await foreach (var _ in reader.LinesAsync(Micros("2026-01-15 10:52:00"), Micros("2026-01-15 11:00:00"), PgLineFormat.Of("%t-%c-").TimeOf, CancellationToken.None))
        {
            count++;
        }

        Assert.Equal(479, count);
        Assert.Equal(2, azure.Lists);
    }

    /// <summary>Azure adds to the newest file every few minutes: a window it has not written past waits.</summary>
    [Fact]
    public async Task A_window_azure_has_not_written_past_is_not_yet_published()
    {
        var source = new PgSource(Endpoint(), utcNow: () => new DateTime(2026, 1, 15, 11, 5, 0, DateTimeKind.Utc), azure: Fixture());

        var ex = await Assert.ThrowsAsync<SourceException>(async () =>
            await RowsAsync((await source.OpenAsync(Window("2026-01-15 10:59:00", "2026-01-15 11:04:00"), CancellationToken.None))!));

        Assert.True(ex.NotYetPublished);
    }

    [Fact]
    public async Task A_window_that_ended_two_hours_ago_is_read_as_it_is()
    {
        var source = new PgSource(Endpoint(), utcNow: () => new DateTime(2026, 1, 15, 13, 10, 0, DateTimeKind.Utc), azure: Fixture());

        var rows = await RowsAsync((await source.OpenAsync(Window("2026-01-15 10:59:00", "2026-01-15 11:04:00"), CancellationToken.None))!);

        Assert.Contains(rows, r => S(r, "level") == "summary");
    }

    /// <summary>
    /// 🔴 Azure writes the hour before's file again with the current one, up to about 25 minutes after that hour ended,
    ///    so a newer file alone does not make the hour before whole: the newest file's last line must be past the window.
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("2026-01-15 11:00:30 UTC-6968cad6.500-LOG:  checkpoint starting: time\n", true)]
    public async Task A_newer_file_counts_only_with_a_line_past_the_window(string newest, bool written)
    {
        var azure = Fixture();
        azure.Add("postgresql_2026_01_15_11_00_00.log", Encoding.UTF8.GetBytes(newest));
        var reader = new AzureLogReader(azure, 1000);

        Assert.Equal(written, await reader.WrittenPastAsync(Micros("2026-01-15 11:00:05"), PgLineFormat.Of("%t-%c-").TimeOf, CancellationToken.None));
    }

    /// <summary>Each file holds its own hour: one whose hour ended before the window is not read, though Azure still writes it.</summary>
    [Fact]
    public async Task A_file_whose_hour_ended_before_the_window_is_not_read()
    {
        var azure = new FakeAzure();
        azure.Add(FileName, File.ReadAllBytes(PgFixtures.AzureDownload), modified: "2026-01-15 11:24:00");   // written again after its hour
        azure.Add("postgresql_2026_01_15_11_00_00.log", Encoding.UTF8.GetBytes("2026-01-15 11:00:30 UTC-6968cad6.500-LOG:  checkpoint starting: time\n"),
            modified: "2026-01-15 11:24:00");
        var reader = new AzureLogReader(azure, 1000);
        var format = PgLineFormat.Of("%t-%c-");

        await foreach (var _ in reader.LinesAsync(Micros("2026-01-15 11:00:20"), Micros("2026-01-15 11:00:40"), format.TimeOf, CancellationToken.None))
        {
        }

        Assert.Equal(1, reader.Stats.Files);
        Assert.True(azure.BytesRead < 200);
    }

    /// <summary>
    /// 🔴 A line past the longest kept is never held whole: it is passed over to its newline and counted, and the lines
    ///    around it are read. Here it spans 40 ranges: first in the file, in its middle, and last with or without a newline.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(240, true)]
    [InlineData(-1, true)]
    [InlineData(-1, false)]
    public async Task A_line_past_the_longest_kept_is_passed_over_and_the_lines_around_it_are_read(int at, bool lastNewline)
    {
        var lines = File.ReadAllLines(PgFixtures.AzureDownload);
        at = at < 0 ? lines.Length + at : at;
        var expected = await TextsAsync(Reader(FileOf(lines.Where((_, i) => i != at), lastNewline), 512), "2026-01-15 10:52:00", "2026-01-15 11:00:00");
        var reader = Reader(FileOf(lines.Select((l, i) => i == at ? l + new string('x', 20_000) : l), lastNewline), 512, maxLineBytes: 16_384);

        var read = await TextsAsync(reader, "2026-01-15 10:52:00", "2026-01-15 11:00:00");

        Assert.Equal(expected, read);
        Assert.Equal(1, reader.Stats.PassedOverIn(Micros("2026-01-15 10:52:00"), Micros("2026-01-15 11:00:00")).Lines);
    }

    /// <summary>
    /// A line passed over counts once, with its size, however often it is read again (as a look-back does), and in the
    /// window of its time only. One with no time of its own takes the line before it's, as the parser does; one with no
    /// line before it read takes the file's hour, so it is not counted in every window that reads it.
    /// </summary>
    [Theory]
    [InlineData("its own time", "2026-01-15 10:57:00")]
    [InlineData("after a line", "2026-01-15 10:57:00")]
    [InlineData("first in the file", "2026-01-15 10:00:00")]
    public async Task A_line_passed_over_counts_once_in_the_window_of_its_time(string where, string window)
    {
        var lines = File.ReadAllLines(PgFixtures.AzureDownload).ToList();
        var at = lines.FindIndex(l => l.StartsWith("2026-01-15 10:57:57", StringComparison.Ordinal));
        var x = new string('x', 20_000);
        switch (where)
        {
            case "its own time":
                lines[at] += x;
                break;
            case "after a line":
                lines.Insert(at + 1, x);
                break;
            default:
                lines.Insert(0, x);
                break;
        }
        long bytes = Encoding.UTF8.GetByteCount(lines.Single(l => l.Length >= x.Length)) + 1;
        var reader = Reader(FileOf(lines), 512, maxLineBytes: 16_384);

        await TextsAsync(reader, "2026-01-15 10:52:00", "2026-01-15 11:00:00");
        await TextsAsync(reader, "2026-01-15 10:52:00", "2026-01-15 11:00:00");

        const long Minute = 60_000_000;
        var start = Micros(window);
        Assert.Equal((1, bytes), reader.Stats.PassedOverIn(start, start + Minute));
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(start - Minute, start));
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(start + Minute, start + 2 * Minute));
    }

    /// <summary>
    /// A line of exactly the longest kept is read, and one byte more is passed over, whether its end or the cap comes at
    /// a range's edge, at its newline, or inside a range.
    /// </summary>
    [Fact]
    public async Task A_line_of_exactly_the_longest_kept_is_read_and_one_byte_longer_is_not()
    {
        var (exact, over, longer, last) = (new string('a', 64), new string('b', 65), new string('c', 200), new string('d', 64));
        var reader = Reader(FileOf(new[] { exact, over, longer, last }), chunkBytes: 64, maxLineBytes: 64);

        var read = await TextsAsync(reader, "2026-01-15 10:00:00", "2026-01-15 11:00:00", _ => null);

        Assert.Equal(new[] { exact, last }, read);
        Assert.Equal((2, 66L + 201), reader.Stats.PassedOverIn(long.MinValue, long.MaxValue));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void A_range_or_a_longest_line_of_nothing_is_refused(int chunkBytes, int maxLineBytes) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureLogReader(new FakeAzure(), 1, chunkBytes: chunkBytes, maxLineBytes: maxLineBytes));

    /// <summary>A line longer than a range is read whole, and a character a range ends inside is read whole.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(512)]
    public async Task A_line_over_several_ranges_is_read_whole(int chunkBytes)
    {
        var lines = new[]
        {
            "2026-01-15 10:52:42 UTC-6968c633.3c4-LOG:  statement: select 1",
            "2026-01-15 10:52:43 UTC-6968c633.3c4-LOG:  statement: select '" + string.Concat(Enumerable.Repeat("é日🙂x", 1_000)) + "'",
            "2026-01-15 10:52:44 UTC-6968c633.3c4-LOG:  statement: select 2",
        };

        var read = await TextsAsync(Reader(FileOf(lines), chunkBytes), "2026-01-15 10:00:00", "2026-01-15 11:00:00");

        Assert.Equal(lines, read);
    }

    /// <summary>
    /// Any file, read in ranges of any size, gives the lines a split on its newlines gives: a newline at either edge of a
    /// range, a character cut by one, an empty line, a last line with no newline. A line past the longest kept is left
    /// out and counted.
    /// </summary>
    [Fact]
    public async Task Any_file_read_in_ranges_of_any_size_gives_its_lines()
    {
        var random = new Random(15);
        string[] pieces = { "a", "é", "日", "🙂" };
        for (var n = 0; n < 600; n++)
        {
            var newline = new[] { 0.3, 0.05, 0.01 }[n % 3];
            var content = new StringBuilder();
            for (var i = random.Next(0, 300); i > 0; i--)
            {
                content.Append(random.NextDouble() < newline ? "\n" : pieces[random.Next(pieces.Length)]);
            }
            var (chunkBytes, maxLineBytes) = (random.Next(1, 65), random.Next(1, 200));
            var lines = content.ToString().Split('\n').ToList();
            if (lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }
            var kept = lines.Where(l => Encoding.UTF8.GetByteCount(l) <= maxLineBytes).ToList();
            var reader = Reader(FileOf(content.ToString()), chunkBytes, maxLineBytes);

            var read = await TextsAsync(reader, "2026-01-15 10:00:00", "2026-01-15 11:00:00", _ => null);

            var at = $"case {n}: ranges of {chunkBytes}, longest kept {maxLineBytes}";
            Assert.True(kept.SequenceEqual(read), at);
            Assert.True(lines.Count - kept.Count == reader.Stats.PassedOverIn(long.MinValue, long.MaxValue).Lines, at);
        }
    }

    /// <summary>
    /// 🔴 A line longer than a range is carried in one buffer, and only each new range is searched for its newline: it
    ///    costs its length, not its length times its ranges. Here 257 ranges, which copying it again for each made 69 MB.
    /// </summary>
    [Fact]
    public async Task A_long_line_costs_its_length_not_its_length_times_its_ranges()
    {
        var line = "2026-01-15 10:52:42 UTC-6968c633.3c4-LOG:  statement: select '" + new string('x', 256 << 10) + "'";
        var reader = Reader(FileOf(new[] { line }), chunkBytes: 1024);
        await using var lines = reader.LinesAsync(Micros("2026-01-15 10:00:00"), Micros("2026-01-15 11:00:00"), AzureTime, CancellationToken.None)
            .GetAsyncEnumerator();
        var read = new List<string>();

        var before = GC.GetAllocatedBytesForCurrentThread();
        while (true)
        {
            var next = lines.MoveNextAsync();
            Assert.True(next.IsCompleted);   // all on this thread, so all its allocations are this thread's
            if (!await next)
            {
                break;
            }
            read.Add(lines.Current.Text);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(new[] { line }, read);
        Assert.True(allocated < 16L * line.Length, $"{allocated:N0} bytes allocated for a line of {line.Length:N0}");
    }

    /// <summary>
    /// 🔴 A line past the longest kept is never shipped, and counts in the count row's <c>unreadable</c> once, with its
    ///    size in <c>log_bytes</c>: in the window of its time, not in the next one, which reads it too.
    /// </summary>
    [Fact]
    public async Task A_line_past_the_longest_kept_counts_as_unreadable_in_its_own_window_only()
    {
        var lines = File.ReadAllLines(PgFixtures.AzureDownload).ToList();
        var line = "2026-01-15 10:57:58 UTC-6968c835.441-LOG:  statement: select '" + new string('x', 20_000) + "'";
        lines.Insert(lines.FindIndex(l => l.StartsWith("2026-01-15 10:58:02", StringComparison.Ordinal)), line);

        foreach (var (from, to, more) in new[] { ("2026-01-15 10:57:00", "2026-01-15 10:58:00", 1), ("2026-01-15 10:58:00", "2026-01-15 10:59:00", 0) })
        {
            var expected = await WindowRowsAsync(Fixture(), from, to);
            var rows = await WindowRowsAsync(FileOf(lines), from, to);

            Assert.Equal(Shipped(expected), Shipped(rows));
            Assert.Equal(Count(expected, "unreadable") + more, Count(rows, "unreadable"));
            Assert.Equal(Count(expected, "log_bytes") + more * (line.Length + 1), Count(rows, "log_bytes"));
        }

        static async Task<List<JsonElement>> WindowRowsAsync(FakeAzure azure, string from, string to)
        {
            var format = PgLineFormat.Of("%t-%c-");
            // Read from the file's start (a probe as long as the file), so the line added moves no window's start.
            var log = new AzureLogReader(azure, 1000, (_, _) => Task.CompletedTask, probeBytes: 1 << 20, chunkBytes: 512, maxLineBytes: 16_384);
            var buffer = new ArrayBufferWriter<byte>();
            var window = new PgWindowReader("orders", Micros(from), Micros(to), new RowSink(buffer), prefix: format,
                sessions: new PgSessionMap(format), lines: log, azureFile: true);
            await window.ReadAsync(log, CancellationToken.None);
            window.WriteCounts();
            return Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        }

        static List<string> Shipped(List<JsonElement> rows) => rows.Where(r => S(r, "level") != "summary").Select(r => r.GetRawText()).ToList();

        static long Count(List<JsonElement> rows, string name) =>
            JsonDocument.Parse(S(rows.Single(r => S(r, "level") == "summary"), "message")).RootElement.GetProperty(name).GetInt64();
    }

    [Fact]
    public void The_list_gives_sizes_in_thousands_of_bytes()
    {
        using var doc = JsonDocument.Parse("""{"name":"postgresql_2026_01_15_10_00_00.log","properties":{"sizeInKb":103,"url":"https://h.example/f?sig=x"}}""");

        Assert.Equal(103_000, ArmAzureLogFiles.Parse(doc.RootElement)!.SizeBytes);
    }

    private sealed class StaticToken : TokenCredential
    {
        public int Asked { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Asked++;
            return new ValueTask<AccessToken>(GetToken(requestContext, cancellationToken));
        }
    }

    private sealed class Answers : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;

        public Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_answer(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string Page1 = """
        {"value":[{"properties":{"createdTime":"2026-01-15T10:00:00+00:00","lastModifiedTime":"2026-01-15T10:59:58+00:00","sizeInKb":70,
          "type":"LOG","url":"https://logs.blob.example/serverlogs/postgresql_2026_01_15_10_00_00.log?sig=x"},
          "id":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.DBforPostgreSQL/flexibleServers/orders/logFiles/postgresql_2026_01_15_10_00_00.log",
          "name":"postgresql_2026_01_15_10_00_00.log","type":"Microsoft.DBforPostgreSQL/flexibleServers/logFiles"}],
         "nextLink":"https://management.azure.com/subscriptions/s/next?page=2"}
        """;

    private const string Page2 = """
        {"value":[{"properties":{"lastModifiedTime":"2026-01-15T11:09:58Z","sizeInKb":3,"url":"https://logs.blob.example/serverlogs/postgresql_2026_01_15_11_00_00.log?sig=y"},
          "name":"postgresql_2026_01_15_11_00_00.log"},
          {"properties":{"lastModifiedTime":"2026-01-15T11:09:58Z","sizeInKb":3},"name":"no-link.log"}]}
        """;

    [Fact]
    public async Task The_list_follows_its_pages_with_the_agents_token()
    {
        var token = new StaticToken();
        var http = new Answers(r => Json(HttpStatusCode.OK, r.RequestUri!.Query.Contains("page=2") ? Page2 : Page1));
        var api = new ArmAzureLogFiles(new HttpClient(http), "00000000-0000-0000-0000-000000000000", "rg-databases", "orders", token);

        var files = await api.ListAsync(CancellationToken.None);

        Assert.Equal(new[] { "postgresql_2026_01_15_10_00_00.log", "postgresql_2026_01_15_11_00_00.log" }, files.Select(f => f.Name));
        Assert.Equal((70_000L, Micros("2026-01-15 10:59:58")), (files[0].SizeBytes, files[0].LastModifiedMicros));
        Assert.Equal(Micros("2026-01-15 10:00:00"), files[0].StartMicros);
        Assert.Equal("https://management.azure.com/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-databases/providers/"
            + "Microsoft.DBforPostgreSQL/flexibleServers/orders/logFiles?api-version=2024-08-01", http.Requests[0].RequestUri!.ToString());
        Assert.All(http.Requests, r => Assert.Equal("Bearer token", r.Headers.Authorization!.ToString()));
        Assert.Equal(1, token.Asked);   // kept until it nearly expires
    }

    /// <summary>🔴 The token goes to Resource Manager only: a next page on any other host is refused, not followed.</summary>
    [Fact]
    public async Task A_next_page_on_another_host_is_refused()
    {
        var http = new Answers(_ => Json(HttpStatusCode.OK, Page1.Replace("https://management.azure.com/subscriptions/s/next", "https://elsewhere.example/next")));
        var api = new ArmAzureLogFiles(new HttpClient(http), "00000000-0000-0000-0000-000000000000", "rg", "orders", new StaticToken());

        var ex = await Assert.ThrowsAsync<SourceException>(() => api.ListAsync(CancellationToken.None));

        Assert.Contains("not on management.azure.com", ex.Message);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AuthorizationFailed", "needs Microsoft.DBforPostgreSQL/flexibleServers/logFiles/read on the server")]
    [InlineData(HttpStatusCode.NotFound, "ResourceNotFound", "no such server (ResourceNotFound)")]
    [InlineData(HttpStatusCode.InternalServerError, "InternalServerError", "failed: 500 InternalServerError")]
    public async Task A_refused_list_says_what_to_change(HttpStatusCode status, string code, string said)
    {
        var http = new Answers(_ => Json(status, "{\"error\":{\"code\":\"" + code + "\",\"message\":\"m\"}}"));
        var api = new ArmAzureLogFiles(new HttpClient(http), "00000000-0000-0000-0000-000000000000", "rg", "orders", new StaticToken());

        var ex = await Assert.ThrowsAsync<SourceException>(() => api.ListAsync(CancellationToken.None));

        Assert.Contains(said, ex.Message);
    }

    [Fact]
    public async Task A_file_is_read_by_range_and_an_expired_link_says_so()
    {
        var http = new Answers(r => r.RequestUri!.Query.Contains("old")
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("abc")) });
        var api = new ArmAzureLogFiles(new HttpClient(http), "00000000-0000-0000-0000-000000000000", "rg", "orders", new StaticToken());

        var bytes = await api.ReadAsync(new AzureLogFile(FileName, 0, 3, "https://logs.blob.example/f?sig=new"), 100, 3, CancellationToken.None);
        await Assert.ThrowsAsync<AzureLogFileLinkException>(() =>
            api.ReadAsync(new AzureLogFile(FileName, 0, 3, "https://logs.blob.example/f?sig=old"), 0, 3, CancellationToken.None));

        Assert.Equal("abc", Encoding.UTF8.GetString(bytes));
        Assert.Equal("bytes=100-102", http.Requests[0].Headers.Range!.ToString());
        Assert.Null(http.Requests[0].Headers.Authorization);   // the link is signed: no token goes with it
    }

    [Fact]
    public void Azures_file_names_say_their_hour()
    {
        Assert.Equal(Micros("2026-01-15 10:00:00"), PgLogFileNames.StartMicros("postgresql_2026_01_15_10_00_00.log"));
        Assert.Equal(PgLogFormat.Stderr, PgLogFileNames.FormatOf("postgresql_2026_01_15_10_00_00.log"));
    }

    [Fact]
    public void An_azure_files_source_is_valid()
    {
        var e = Endpoint();

        Assert.Empty(new PostgresEngine().Validate(e));
        Assert.Equal("cloud", e.Kind);
    }

    [Theory]
    [InlineData("azure_subscription", "not-a-guid", "options.azure_subscription: the server's subscription id")]
    [InlineData("azure_resource_group", "", "options.azure_resource_group: the server's resource group")]
    [InlineData("azure_resource_group", "ends-with-dot.", "options.azure_resource_group")]
    [InlineData("azure_server", "Orders", "options.azure_server: the flexible server's name")]
    [InlineData("azure_server", "orders.postgres.database.azure.com", "options.azure_server")]
    [InlineData("rds_region", "eu-west-1", "options.rds_region: only with log_source: rds_api")]
    [InlineData("log_directory", "/var/log/pg", "options.log_directory: only with log_source: file")]
    public void An_azure_files_source_says_what_is_wrong(string key, string value, string problem)
    {
        var e = Endpoint();
        e.Options[key] = value;

        Assert.Contains(new PostgresEngine().Validate(e), p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Fact]
    public void Azure_options_belong_to_azure_files_only()
    {
        var file = new EndpointConfig
        {
            Alias = "vm", Engine = "postgres", Host = "10.0.0.5", Username = "monitor",
            Options = new Dictionary<string, string> { ["log_source"] = "file", ["log_directory"] = "/var/log/postgresql", ["azure_server"] = "orders" },
        };

        Assert.Contains(new PostgresEngine().Validate(file), p => p == "options.azure_server: only with log_source: azure_files, azure_log_analytics, azure_storage or azure_event_hub");
    }

    [Theory]
    [InlineData(0, "fail", "set the server parameter logfiles.download_enable = on")]
    [InlineData(72, "ok", "72 log files, the oldest from 2026-01-15 10:00 UTC")]
    public void The_probe_says_how_many_files_azure_keeps(int files, string status, string said)
    {
        var check = PgProbeChecks.AzureLogFiles("orders", files, Micros("2026-01-15 10:00:00"));

        Assert.Equal(("log_files", status), (check.Name, check.Status));
        Assert.Contains(said, check.Message);
    }
}
