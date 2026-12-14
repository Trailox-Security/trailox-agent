using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Trailox.Agent.Config;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// <c>log_source: azure_storage</c>: the hourly blobs a diagnostic setting writes to a storage account, read in ranges
/// and made the lines of the server log download, end to end from the blob service's answers to the rows of a window.
/// </summary>
public class AzureStorageLogsTests
{
    private const string Account = "logsaccount";
    private static readonly string Id = AzureRecords.OrdersId;
    private static readonly string Prefix = "resourceId=" + AzureRecords.OrdersId;
    private static readonly DateTime Later = new(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
    private const long Hour = 3_600_000_000L;

    private static long Micros(string utc) =>
        (DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    private static DateTime At(string utc) => DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc);

    /// <summary>A container as the blob service answers it: names in order, append blobs that can grow.</summary>
    private sealed class FakeBlobs : IAzureLogBlobs
    {
        private readonly SortedDictionary<string, (List<byte> Bytes, long Modified)> _blobs = new(StringComparer.Ordinal);

        public List<(string Prefix, int Max)> Lists { get; } = new();
        public int Reads { get; private set; }

        public void Append(string name, string text, long modifiedMicros = 0)
        {
            if (!_blobs.TryGetValue(name, out var blob))
            {
                blob = (new List<byte>(), modifiedMicros);
            }
            blob.Bytes.AddRange(Encoding.UTF8.GetBytes(text));
            _blobs[name] = (blob.Bytes, Math.Max(blob.Modified, modifiedMicros));
        }

        public long Size(string name) => _blobs[name].Bytes.Count;

        public Task<IReadOnlyList<AzureLogBlob>> ListAsync(string prefix, int max, CancellationToken ct)
        {
            Lists.Add((prefix, max));
            return Task.FromResult<IReadOnlyList<AzureLogBlob>>(_blobs.Where(b => b.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Take(max).Select(b => new AzureLogBlob(b.Key, b.Value.Modified, b.Value.Bytes.Count)).ToList());
        }

        public Task<byte[]> ReadAsync(string name, long offset, int count, CancellationToken ct)
        {
            Reads++;
            if (!_blobs.TryGetValue(name, out var blob) || offset >= blob.Bytes.Count)
            {
                return Task.FromResult(Array.Empty<byte>());
            }
            return Task.FromResult(blob.Bytes.Skip((int)offset).Take((int)Math.Min(count, blob.Bytes.Count - offset)).ToArray());
        }
    }

    /// <summary>The rows, each as its record in the blob of its own hour, as a diagnostic setting files them.</summary>
    private static FakeBlobs BlobsOf(IEnumerable<AzureLogRow> rows, string resourceId = AzureRecords.OrdersId, FakeBlobs? into = null)
    {
        var blobs = into ?? new FakeBlobs();
        foreach (var row in rows)
        {
            var hour = row.Micros / Hour * Hour;
            blobs.Append(AzureStorageNames.HourName("resourceId=" + resourceId.ToUpperInvariant(), hour),
                AzureRecords.Record(row, resourceId) + "\n", hour + Hour + 69_000_000);
        }
        return blobs;
    }

    /// <summary>Log Analytics as the same records' rows, all at once, in order: what the storage reader is held to.</summary>
    private sealed class OneQuery : IAzureLogQuery
    {
        private readonly IReadOnlyList<AzureLogRow> _rows;

        public OneQuery(IReadOnlyList<AzureLogRow> rows) => _rows = rows;

        public Task<AzureLogPage> RowsAsync(AzureLogTarget target, long fromMicros, long toMicros, AzureLogPosition? after, int max, CancellationToken ct)
        {
            var rows = _rows.Where(r => r.Micros >= fromMicros && r.Micros < toMicros)
                .Where(r => after is not { } p || r.Ticks > p.Ticks || (r.Ticks == p.Ticks && string.CompareOrdinal(r.ItemId, p.ItemId) > 0))
                .OrderBy(r => r.Ticks).ThenBy(r => r.ItemId, StringComparer.Ordinal).Take(max).ToList();
            return Task.FromResult(new AzureLogPage(rows, 1, Partial: false));
        }

        public Task<bool> AnyFromAsync(AzureLogTarget target, long micros, CancellationToken ct) => Task.FromResult(_rows.Any(r => r.Micros >= micros));

        public Task<IReadOnlyList<AzureLogTableRows>> TablesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AzureLogTableRows>>(
            new[] { new AzureLogTableRows(AzureLogTables.ResourceSpecific, "", _rows.Count, _rows.Max(r => r.Micros)) });

        public Task<long?> OldestMicrosAsync(AzureLogTarget target, CancellationToken ct) => Task.FromResult<long?>(_rows.Min(r => r.Micros));
    }

    private static EndpointConfig Endpoint(string source = PostgresEngine.LogSourceAzureStorage) => new()
    {
        Alias = "orders",
        Engine = "postgres",
        Host = "orders.postgres.database.azure.com",
        Port = 5432,
        Username = "monitor",
        StoreRawQueryText = true,
        Options = source == PostgresEngine.LogSourceAzureStorage
            ? new Dictionary<string, string>
            {
                ["log_source"] = source,
                ["azure_subscription"] = AzureRecords.Subscription,
                ["azure_resource_group"] = "rg-databases",
                ["azure_server"] = "orders",
                ["azure_storage_account"] = Account,
            }
            : new Dictionary<string, string>
            {
                ["log_source"] = source,
                ["azure_subscription"] = AzureRecords.Subscription,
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

    private static async Task<List<JsonElement>> ShippedAsync(PgSource source, string from, string to) =>
        (await RowsAsync((await source.OpenAsync(Window(from, to), CancellationToken.None))!)).Where(r => S(r, "level") != "summary").ToList();

    private static Func<string, long?> TimeOf => PgLineFormat.Of(PgSource.AzureDefaultPrefix).TimeOf;

    private static async Task<List<string>> LinesAsync(AzureStorageLogReader reader, string from, string to)
    {
        var lines = new List<string>();
        await foreach (var line in reader.LinesAsync(Micros(from), Micros(to), TimeOf, CancellationToken.None))
        {
            lines.Add(line.Text);
        }
        return lines;
    }

    private static AzureStorageLogReader Reader(IAzureLogBlobs blobs, int probeBytes = AzureStorageLogReader.ProbeBytes,
        int chunkBytes = AzureStorageLogReader.ChunkBytes, DateTime? now = null, int maxRecordBytes = AzureStorageLogReader.MaxRecordBytes) =>
        new(blobs, Id, 100, () => now ?? Later, (_, _) => Task.CompletedTask, probeBytes, chunkBytes, maxRecordBytes);

    /// <summary>
    /// A row as both sources must give it. One field may differ, for a reason that is not the source's: the storage
    /// reader begins a little before the window (where halving the blob lands), so it can see the sign-in of a session
    /// that began before the window, and Log Analytics, read from the window, does not (as for the download).
    /// </summary>
    private static string Same(JsonElement row, string windowStart)
    {
        var began = PgSessionId.StartMicros(S(row, "session_id"));
        return began < Micros(windowStart) && S(row, "message").StartsWith("disconnection:", StringComparison.Ordinal)
            ? row.GetRawText().Replace("\"application_name\":\"\"", "\"application_name\":null", StringComparison.Ordinal)
            : row.GetRawText();
    }

    /// <summary>
    /// 🔴 The same records read from a storage account and from Log Analytics ship the same rows: each record is made
    ///    the line its row makes, so every step after the line is the same.
    /// </summary>
    [Theory]
    [InlineData("traffic", "2026-01-15 15:32:00", "2026-01-15 15:36:00")]
    [InlineData("traffic", "2026-01-15 15:30:00", "2026-01-15 15:39:00")]
    [InlineData("odd", "2026-01-15 16:51:00", "2026-01-15 16:54:00")]
    public async Task A_window_ships_the_same_rows_from_storage_as_from_log_analytics(string fixture, string from, string to)
    {
        var rows = AzureRecords.FixtureRows(fixture);
        var logAnalytics = new PgSource(Endpoint(PostgresEngine.LogSourceAzureLogAnalytics), utcNow: () => Later, logAnalytics: new OneQuery(rows));
        var storage = new PgSource(Endpoint(), utcNow: () => Later, storage: BlobsOf(rows));

        var fromRows = await ShippedAsync(logAnalytics, from, to);
        var fromBlobs = await ShippedAsync(storage, from, to);

        Assert.NotEmpty(fromBlobs);
        Assert.Equal(fromRows.Select(r => Same(r, from)), fromBlobs.Select(r => Same(r, from)));
    }

    /// <summary>A window across an hour reads the end of one blob and the start of the next, in order.</summary>
    [Fact]
    public async Task A_window_across_an_hour_reads_both_blobs_in_order()
    {
        var rows = AzureRecords.FixtureRows("traffic").Concat(AzureRecords.FixtureRows("odd")).ToList();
        var all = rows.Select(r => r.Line()).ToList();
        var reader = Reader(BlobsOf(rows), probeBytes: 4096);

        var lines = await LinesAsync(reader, "2026-01-15 15:39:00", "2026-01-15 16:51:00");

        var start = all.IndexOf(lines[0]);
        Assert.Equal(all.Skip(start).Take(lines.Count), lines);
        Assert.All(rows.Where(r => r.Micros >= Micros("2026-01-15 15:39:00") && r.Micros < Micros("2026-01-15 16:51:00")),
            r => Assert.Contains(r.Line(), lines));
        Assert.True(rows[start].Micros <= Micros("2026-01-15 15:38:55"), "begins at or before the window less the margin");
        Assert.True(rows[start + lines.Count - 1].Micros > Micros("2026-01-15 16:51:05"), "ends with the first record past the margin");
        Assert.Equal(2, reader.Stats.Files);
    }

    /// <summary>A window late in its hour reads that part of the blob: its start is found by halving the blob on record times.</summary>
    [Fact]
    public async Task A_windows_start_is_found_by_halving_the_blob_not_by_reading_it_all()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var blobs = BlobsOf(rows);
        var size = blobs.Size(AzureStorageNames.HourName(Prefix, Micros("2026-01-15 15:00:00")));
        var reader = Reader(blobs, probeBytes: 2048);

        var lines = await LinesAsync(reader, "2026-01-15 15:38:00", "2026-01-15 15:38:30");

        Assert.Contains(rows.First(r => r.Micros >= Micros("2026-01-15 15:38:00")).Line(), lines);
        Assert.True(reader.Stats.Bytes < size / 2, $"{reader.Stats.Bytes} of {size} bytes");
    }

    [Fact]
    public async Task Small_ranges_give_the_same_lines_as_one()
    {
        var blobs = BlobsOf(AzureRecords.FixtureRows("odd"));

        var whole = await LinesAsync(Reader(blobs), "2026-01-15 16:50:00", "2026-01-15 16:55:00");
        var ranges = await LinesAsync(Reader(blobs, probeBytes: 512, chunkBytes: 700), "2026-01-15 16:50:00", "2026-01-15 16:55:00");

        Assert.Equal(whole, ranges);
        Assert.True(whole.Count > 50, $"{whole.Count} lines");
    }

    /// <summary>
    /// A line reaches its blob about 1 to 2½ minutes after it is written: a window is read once the server's first
    /// record after it was written 3 minutes ago. The traffic fixture's first record from 15:36 is 15:36:03.4, from
    /// 15:39:30 it is 15:39:31.5, and its newest is 15:39:55.5.
    /// </summary>
    [Theory]
    [InlineData("2026-01-15 15:32:00", "2026-01-15 15:36:00", "2026-01-15 15:45:00", true)]
    [InlineData("2026-01-15 15:34:00", "2026-01-15 15:39:30", "2026-01-15 15:42:00", false)]
    [InlineData("2026-01-15 15:34:00", "2026-01-15 15:39:30", "2026-01-15 15:42:40", true)]
    [InlineData("2026-01-15 15:35:00", "2026-01-15 15:40:00", "2026-01-15 15:45:00", false)]
    [InlineData("2026-01-15 15:32:00", "2026-01-15 15:36:00", "2026-01-15 16:37:00", true)]
    public async Task A_recent_window_waits_for_a_record_past_its_end(string from, string to, string now, bool read)
    {
        var source = new PgSource(Endpoint(), utcNow: () => At(now), storage: BlobsOf(AzureRecords.FixtureRows("traffic")));

        var open = async () => await RowsAsync((await source.OpenAsync(Window(from, to), CancellationToken.None))!);

        if (read)
        {
            Assert.Contains(await open(), r => S(r, "level") == "summary");
        }
        else
        {
            Assert.True((await Assert.ThrowsAsync<SourceException>(open)).NotYetPublished);
        }
    }

    /// <summary>
    /// 🔴 No record after a window is never read as an empty window: the platform's own sign-ins write records every
    ///    minute, so silence means the server stopped or nothing sends its log there any more.
    /// </summary>
    [Fact]
    public async Task An_old_window_with_no_record_after_it_fails_and_says_why()
    {
        var source = new PgSource(Endpoint(), utcNow: () => At("2026-01-15 17:00:00"), storage: BlobsOf(AzureRecords.FixtureRows("traffic")));

        var ex = await Assert.ThrowsAsync<SourceException>(async () =>
            await RowsAsync((await source.OpenAsync(Window("2026-01-15 15:39:00", "2026-01-15 15:40:00"), CancellationToken.None))!));

        Assert.False(ex.NotYetPublished);
        Assert.Contains("no record of orders in storage account logsaccount after the window: the server is stopped, or nothing sends "
            + "its PostgreSQLLogs there any more (check its diagnostic setting)", ex.Message);
    }

    /// <summary>
    /// 🔴 Lines written just before a server stops reach the storage account only when it starts again, and land in the
    ///    blob of their own, older hour, after the lines before them (measured: 20 hours late). Whether they land before
    ///    or after the first record written after the restart is not measured: the window waits until that record was
    ///    written 3 minutes ago, and then holds every line of it.
    /// </summary>
    [Fact]
    public async Task Lines_written_before_a_stop_are_read_once_they_land_in_their_own_hour()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var window = Window("2026-01-15 15:37:00", "2026-01-15 15:39:00");
        var whole = await ShippedAsync(new PgSource(Endpoint(), utcNow: () => Later, storage: BlobsOf(rows)), "2026-01-15 15:37:00", "2026-01-15 15:39:00");
        var cut = Micros("2026-01-15 15:38:00");
        var blobs = BlobsOf(rows.Where(r => r.Micros < cut));
        var stopped = new PgSource(Endpoint(), utcNow: () => At("2026-01-16 08:00:00"), storage: blobs);

        var refused = await Assert.ThrowsAsync<SourceException>(async () => await RowsAsync((await stopped.OpenAsync(window, CancellationToken.None))!));
        Assert.False(refused.NotYetPublished);

        // The first record after the restart has landed, and the lines from before the stop not yet.
        var restart = rows[0] with { Ticks = new DateTime(2026, 1, 16, 9, 2, 0, DateTimeKind.Utc).Ticks };
        BlobsOf(new[] { restart }, into: blobs);
        var justStarted = new PgSource(Endpoint(), utcNow: () => At("2026-01-16 09:03:00"), storage: blobs);

        var waiting = await Assert.ThrowsAsync<SourceException>(async () => await RowsAsync((await justStarted.OpenAsync(window, CancellationToken.None))!));
        Assert.True(waiting.NotYetPublished);

        BlobsOf(rows.Where(r => r.Micros >= cut), into: blobs);
        var started = new PgSource(Endpoint(), utcNow: () => At("2026-01-16 09:05:01"), storage: blobs);

        var shipped = await ShippedAsync(started, "2026-01-15 15:37:00", "2026-01-15 15:39:00");

        Assert.Contains(shipped, r => S(r, "ts").StartsWith("2026-01-15T15:38", StringComparison.Ordinal));
        Assert.Equal(whole.Select(r => r.GetRawText()), shipped.Select(r => r.GetRawText()));
    }

    /// <summary>
    /// 🔴 A RECORD IN A LATER HOUR'S BLOB SAYS NOTHING OF AN EARLIER BLOB'S LAST APPEND: an hour's blob took its last
    ///    append up to 125 s after the hour, and the next hour's first record can land before it (measured margins of
    ///    seconds). The window waits until its first record after it was written 3 minutes ago, in whichever blob.
    ///    Here the 15:00 blob's last minute lands after a record of 16:01:05 has reached the 16:00 blob.
    /// </summary>
    [Fact]
    public async Task A_window_ending_on_the_hour_waits_for_the_earlier_blobs_last_append()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var cut = Micros("2026-01-15 15:39:00");
        var blobs = BlobsOf(rows.Where(r => r.Micros < cut));
        BlobsOf(new[] { rows[0] with { Ticks = new DateTime(2026, 1, 15, 16, 1, 5, DateTimeKind.Utc).Ticks } }, into: blobs);
        var early = new PgSource(Endpoint(), utcNow: () => At("2026-01-15 16:02:00"), storage: blobs);

        var waiting = await Assert.ThrowsAsync<SourceException>(async () =>
            await RowsAsync((await early.OpenAsync(Window("2026-01-15 15:35:00", "2026-01-15 16:00:00"), CancellationToken.None))!));
        Assert.True(waiting.NotYetPublished);

        BlobsOf(rows.Where(r => r.Micros >= cut), into: blobs);
        var settled = new PgSource(Endpoint(), utcNow: () => At("2026-01-15 16:04:06"), storage: blobs);

        var shipped = await ShippedAsync(settled, "2026-01-15 15:35:00", "2026-01-15 16:00:00");

        Assert.Contains(shipped, r => S(r, "ts").StartsWith("2026-01-15T15:39", StringComparison.Ordinal));
    }

    /// <summary>A record of another server in the blob is not this server's log: not read, and not counted as unreadable.</summary>
    [Fact]
    public async Task Another_servers_record_in_a_blob_is_not_read_nor_counted()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var expected = await LinesAsync(Reader(BlobsOf(rows)), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var mixed = new FakeBlobs();
        foreach (var row in rows)
        {
            BlobsOf(new[] { row }, into: mixed);
            mixed.Append(AzureStorageNames.HourName(Prefix, row.Micros / Hour * Hour),
                AzureRecords.Record(row with { Message = row.Message + " elsewhere" }, Id[..Id.LastIndexOf('/')] + "/ORDERS-R1") + "\n");
        }
        var reader = Reader(mixed);

        var lines = await LinesAsync(reader, "2026-01-15 15:33:00", "2026-01-15 15:35:00");

        Assert.Equal(expected, lines);
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(long.MinValue, long.MaxValue));
    }

    /// <summary>
    /// 🔴 A record past the longest kept is never held whole: it is passed over to its newline and counted unreadable,
    ///    and the records around it are read. Here it spans 40 ranges.
    /// </summary>
    [Fact]
    public async Task A_record_past_the_longest_kept_is_passed_over_and_counted_unreadable()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        Assert.All(rows, r => Assert.True(Encoding.UTF8.GetByteCount(AzureRecords.Record(r, Id)) < 16_384));
        var at = rows.ToList().FindIndex(r => r.Micros >= Micros("2026-01-15 15:34:00"));
        var expected = await LinesAsync(Reader(BlobsOf(rows.Where((_, i) => i != at)), 256, 512), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var blobs = BlobsOf(rows.Select((r, i) => i == at ? r with { Message = r.Message + new string('x', 20_000) } : r));
        var reader = Reader(blobs, 256, 512, maxRecordBytes: 16_384);

        var lines = await LinesAsync(reader, "2026-01-15 15:33:00", "2026-01-15 15:35:00");

        Assert.Equal(expected, lines);
        Assert.Equal(1, reader.Stats.PassedOverIn(Micros("2026-01-15 15:33:00"), Micros("2026-01-15 15:35:00")).Lines);
    }

    /// <summary>The first record after a time passes over a record past the longest kept, to the next one.</summary>
    [Fact]
    public async Task The_first_record_after_a_time_passes_over_a_record_past_the_longest_kept()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var at = rows.ToList().FindIndex(r => r.Micros >= Micros("2026-01-15 15:36:00"));
        var blobs = BlobsOf(rows.Select((r, i) => i == at ? r with { Message = r.Message + new string('x', 20_000) } : r));

        var first = await Reader(blobs, 256, 512, maxRecordBytes: 16_384).FirstRecordAtOrAfterAsync(Micros("2026-01-15 15:36:00"), CancellationToken.None);

        Assert.Equal(Micros("2026-01-15 15:36:11.434"), first);
    }

    /// <summary>The server's record with no text is counted as unreadable, and joins no record before it.</summary>
    [Fact]
    public async Task A_record_with_no_text_is_counted_as_unreadable()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var expected = await LinesAsync(Reader(BlobsOf(rows)), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var at = rows.ToList().FindIndex(r => r.Micros >= Micros("2026-01-15 15:34:00"));
        var blobs = BlobsOf(rows.Take(at));
        blobs.Append(AzureStorageNames.HourName(Prefix, Micros("2026-01-15 15:00:00")),
            AzureRecords.Record(rows[at] with { Message = "" }, Id) + "\n");
        BlobsOf(rows.Skip(at), into: blobs);
        var reader = Reader(blobs);

        var lines = await LinesAsync(reader, "2026-01-15 15:33:00", "2026-01-15 15:35:00");

        Assert.Equal(expected, lines);
        Assert.Equal(1, reader.Stats.PassedOverIn(Micros("2026-01-15 15:33:00"), Micros("2026-01-15 15:35:00")).Lines);
    }

    /// <summary>
    /// The server's record that cannot be made a line, as each kind is written to a blob: <paramref name="what"/>, from
    /// <paramref name="row"/>, at <paramref name="atUtc"/> where it has a time of its own.
    /// </summary>
    private static string UnreadableRecord(string what, AzureLogRow row, string atUtc)
    {
        var at = row with { Ticks = At(atUtc).Ticks };
        switch (what)
        {
            case "no text":
                return AzureRecords.Record(at with { Message = "" }, Id);
            case "past the longest kept":
                return AzureRecords.Record(at with { Message = at.Message + new string('x', 20_000) }, Id);
            case "no time":
                var record = JsonNode.Parse(AzureRecords.Record(row, Id))!.AsObject();
                record.Remove("time");
                return record.ToJsonString();
            default:
                return "not a record";
        }
    }

    /// <summary>
    /// The traffic fixture's blob with a record after its records up to <paramref name="afterUtc"/>'s second: the one
    /// <paramref name="record"/> makes from the record that follows it.
    /// </summary>
    private static FakeBlobs WithRecord(Func<AzureLogRow, string> record, string afterUtc)
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var next = rows.ToList().FindIndex(r => r.Micros >= Micros(afterUtc) + 1_000_000);
        var blobs = BlobsOf(rows.Take(next));
        blobs.Append(AzureStorageNames.HourName(Prefix, Micros("2026-01-15 15:00:00")), record(rows[next]) + "\n");
        return BlobsOf(rows.Skip(next), into: blobs);
    }

    /// <summary>
    /// 🔴 A record that cannot be made a line counts in the count row's <c>unreadable</c> once, with its size in
    ///    <c>log_bytes</c>, in the window of its time: not also in the window before, which reads 5 s past its end, nor
    ///    in the window after, whose look-back for a session's sign-in reads it again. One with no time of its own takes
    ///    the time of the record before it.
    /// </summary>
    [Theory]
    [InlineData("no text", "2026-01-15 15:30:58")]
    [InlineData("past the longest kept", "2026-01-15 15:30:58")]
    [InlineData("no time", "2026-01-15 15:31:06")]
    [InlineData("not a record", "2026-01-15 15:31:06")]
    public async Task An_unreadable_record_counts_once_in_the_window_of_its_time(string what, string after)
    {
        var line = "";
        var blobs = WithRecord(r => line = UnreadableRecord(what, r, "2026-01-15 15:31:02"), after);
        long size = Encoding.UTF8.GetByteCount(line) + 1;
        var added = new List<(string Window, long Unreadable, long LogBytes)>();

        foreach (var (from, to) in new[]
                 {
                     ("2026-01-15 15:30:00", "2026-01-15 15:31:00"),
                     ("2026-01-15 15:31:00", "2026-01-15 15:32:00"),
                     ("2026-01-15 15:32:00", "2026-01-15 15:33:00"),
                 })
        {
            var expected = await WindowRowsAsync(BlobsOf(AzureRecords.FixtureRows("traffic")), from, to);
            var rows = await WindowRowsAsync(blobs, from, to);

            Assert.Equal(Shipped(expected), Shipped(rows));
            added.Add((from[11..], Count(rows, "unreadable") - Count(expected, "unreadable"), Count(rows, "log_bytes") - Count(expected, "log_bytes")));
        }

        Assert.Equal(new[] { ("15:30:00", 0L, 0L), ("15:31:00", 1L, size), ("15:32:00", 0L, 0L) }, added);
        Assert.True(Count(await WindowRowsAsync(blobs, "2026-01-15 15:32:00", "2026-01-15 15:33:00"), "look_backs") > 0);

        static async Task<List<JsonElement>> WindowRowsAsync(FakeBlobs blobs, string from, string to)
        {
            var format = PgLineFormat.Of(PgSource.AzureDefaultPrefix);
            // Ranges of 2 KB, so a window begins a few records before its start and a look-back reaches further back.
            var log = Reader(blobs, probeBytes: 2048, chunkBytes: 2048, maxRecordBytes: 16_384);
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

    /// <summary>
    /// A record passed over is kept by its place in the blob: read again (a look-back, the next window's margin), it is
    /// the same one, with its size, at the same time. One with no time of its own takes the record before it's; one with
    /// none before it in the blob takes the blob's hour, which every read of it gives too.
    /// </summary>
    [Theory]
    [InlineData("no text", "2026-01-15 15:30:58", "2026-01-15 15:31:00")]
    [InlineData("past the longest kept", "2026-01-15 15:30:58", "2026-01-15 15:31:00")]
    [InlineData("no time", "2026-01-15 15:31:06", "2026-01-15 15:31:00")]
    [InlineData("not a record", "2026-01-15 15:31:06", "2026-01-15 15:31:00")]
    [InlineData("no time", "2026-01-15 15:00:00", "2026-01-15 15:00:00")]
    public async Task A_record_passed_over_counts_once_in_the_window_of_its_time(string what, string after, string window)
    {
        var line = "";
        var blobs = WithRecord(r => line = UnreadableRecord(what, r, "2026-01-15 15:31:02"), after);
        // A probe as long as the blob: every stretch is read from the blob's start, so every one reads the record.
        var reader = Reader(blobs, probeBytes: 1 << 20, chunkBytes: 512, maxRecordBytes: 16_384);

        await LinesAsync(reader, "2026-01-15 15:30:00", "2026-01-15 15:32:00");
        await LinesAsync(reader, "2026-01-15 15:31:00", "2026-01-15 15:33:00");
        await LinesAsync(reader, "2026-01-15 15:00:00", "2026-01-15 15:01:00");

        const long Minute = 60_000_000;
        var start = Micros(window);
        long size = Encoding.UTF8.GetByteCount(line) + 1;
        Assert.Equal((1, size), reader.Stats.PassedOverIn(long.MinValue, long.MaxValue));
        Assert.Equal((1, size), reader.Stats.PassedOverIn(start, start + Minute));
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(start - Minute, start));
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(start + Minute, start + 2 * Minute));
    }

    /// <summary>A record past the longest kept whose start names another server is not the server's log: not counted.</summary>
    [Fact]
    public async Task A_record_past_the_longest_kept_of_another_server_is_not_counted()
    {
        var other = Id[..Id.LastIndexOf('/')] + "/ORDERS-R1";
        var blobs = WithRecord(r => AzureRecords.Record(r with { Message = r.Message + new string('x', 20_000) }, other), "2026-01-15 15:31:06");
        var reader = Reader(blobs, 256, 512, maxRecordBytes: 16_384);

        var lines = await LinesAsync(reader, "2026-01-15 15:31:00", "2026-01-15 15:32:00");

        Assert.Equal(await LinesAsync(Reader(BlobsOf(AzureRecords.FixtureRows("traffic")), 256, 512), "2026-01-15 15:31:00", "2026-01-15 15:32:00"), lines);
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(long.MinValue, long.MaxValue));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 0)]
    public void A_probe_a_range_or_a_longest_record_of_nothing_is_refused(int probeBytes, int chunkBytes, int maxRecordBytes) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Reader(new FakeBlobs(), probeBytes, chunkBytes, maxRecordBytes: maxRecordBytes));

    /// <summary>
    /// The oldest kept is the first record of the server's first blob: one list of one name, and one read. A window
    /// before it, in the same hour, is before the log, not an empty window.
    /// </summary>
    [Fact]
    public async Task The_oldest_kept_is_the_servers_first_record()
    {
        var blobs = BlobsOf(AzureRecords.FixtureRows("traffic").Concat(AzureRecords.FixtureRows("odd")));
        // A replica's name begins with the primary's: its blobs, an hour older, are not the primary's.
        BlobsOf(new[] { AzureRecords.FixtureRows("odd")[0] with { Ticks = new DateTime(2026, 1, 15, 14, 10, 0, DateTimeKind.Utc).Ticks } },
            Id + "-R1", blobs);

        var oldest = await Reader(blobs).OldestMicrosAsync(CancellationToken.None);

        Assert.Equal(Micros("2026-01-15 15:30:02.282"), oldest);
        Assert.Equal((Prefix + "/y=", 1), blobs.Lists.Single());
        Assert.Equal(1, blobs.Reads);
    }

    /// <summary>
    /// A name whose hour is written in other digits (Unicode has many) is no hour: it is passed over, never a failure of
    /// every read of the server.
    /// </summary>
    [Fact]
    public async Task A_name_in_other_digits_is_no_hour_and_is_passed_over()
    {
        var planted = Prefix + "/y=\u0662\u0660\u0662\u0666/m=01/d=15/h=15/m=00/PT1H.json";
        var rows = AzureRecords.FixtureRows("traffic");
        var expected = await LinesAsync(Reader(BlobsOf(rows)), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var blobs = BlobsOf(rows);
        blobs.Append(planted, AzureRecords.Record(rows[0], Id) + "\n");

        Assert.Null(AzureStorageNames.HourMicros(planted));
        Assert.Equal(expected, await LinesAsync(Reader(blobs), "2026-01-15 15:33:00", "2026-01-15 15:35:00"));
    }

    /// <summary>
    /// The first record at or after a time, in whichever blob it is, however long the records are (here each is longer
    /// than the probe and some longer than a range): the one fact the readiness rule reads.
    /// </summary>
    [Theory]
    [InlineData("2026-01-15 15:36:00", "2026-01-15 15:36:03.436")]
    [InlineData("2026-01-15 15:39:55.600", "2026-01-16 09:02:00")]
    [InlineData("2026-01-16 09:02:00.001", null)]
    public async Task The_first_record_after_a_time_is_found_in_any_blob(string after, string? found)
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var padded = rows.Select(r => r with { Message = r.Message + new string('x', 700) }).ToList();
        var blobs = BlobsOf(padded);
        BlobsOf(new[] { padded[0] with { Ticks = new DateTime(2026, 1, 16, 9, 2, 0, DateTimeKind.Utc).Ticks } }, into: blobs);

        var first = await Reader(blobs, probeBytes: 256, chunkBytes: 512, now: At("2026-01-20 00:00:00"))
            .FirstRecordAtOrAfterAsync(Micros(after), CancellationToken.None);

        Assert.Equal(found == null ? null : Micros(found), first);
    }

    [Fact]
    public void A_blobs_name_is_its_servers_and_its_hour()
    {
        var name = AzureStorageNames.HourName(Prefix, Micros("2026-01-05 07:20:00"));

        Assert.Equal("resourceId=/SUBSCRIPTIONS/00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/RG-DATABASES/PROVIDERS/"
            + "MICROSOFT.DBFORPOSTGRESQL/FLEXIBLESERVERS/ORDERS/y=2026/m=01/d=05/h=07/m=00/PT1H.json", name);
        Assert.Equal(Prefix, AzureStorageNames.ServerPrefix(Id));
        Assert.Equal(Micros("2026-01-05 07:00:00"), AzureStorageNames.HourMicros(name));
        Assert.Null(AzureStorageNames.HourMicros(Prefix + "/y=2026/m=01/d=05/h=07/m=00/other.json"));
        Assert.Null(AzureStorageNames.HourMicros(Prefix + "/y=2026/m=13/d=05/h=07/m=00/PT1H.json"));
    }

    // ---- the blob service ----

    /// <summary>Answers each request in turn, the last answer from then on, and keeps what was sent.</summary>
    private sealed class Api : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _answers;

        public Api(params Func<HttpResponseMessage>[] answers) => _answers = new Queue<Func<HttpResponseMessage>>(answers);

        public List<(string Url, string? Auth, string? Version, string? Range)> Sent { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var v) ? v.Single() : null;
            Sent.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), Header("x-ms-version"), Header("x-ms-range")));
            return Task.FromResult((_answers.Count > 1 ? _answers.Dequeue() : _answers.Peek())());
        }
    }

    private sealed class Token : TokenCredential
    {
        public List<string> Scopes { get; } = new();

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Scopes.AddRange(requestContext.Scopes);
            return new ValueTask<AccessToken>(GetToken(requestContext, cancellationToken));
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body, string? code = null)
    {
        var answer = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };
        if (code != null)
        {
            answer.Headers.Add("x-ms-error-code", code);
        }
        return answer;
    }

    private static string Listing(string? next, params (string Name, long Size)[] blobs) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults ServiceEndpoint=\"https://logsaccount.blob.core.windows.net/\" "
        + "ContainerName=\"insights-logs-postgresqllogs\"><Prefix>p</Prefix><Blobs>"
        + string.Concat(blobs.Select(b => $"<Blob><Name>{b.Name}</Name><Properties><Creation-Time>Thu, 15 Jan 2026 15:02:09 GMT</Creation-Time>"
            + $"<Last-Modified>Thu, 15 Jan 2026 16:01:09 GMT</Last-Modified><Content-Length>{b.Size}</Content-Length>"
            + "<BlobType>AppendBlob</BlobType></Properties></Blob>"))
        + $"</Blobs><NextMarker>{next}</NextMarker></EnumerationResults>";

    private static ArmAzureStorageLogs Service(Api api, Token? token = null, List<TimeSpan>? waits = null) =>
        new(new HttpClient(api), Account, AzureStorageNames.DefaultContainer, "orders", token ?? new Token(),
            (wait, _) => { waits?.Add(wait); return Task.CompletedTask; });

    /// <summary>The list is asked page by page with the agent's token for the blob service, for the server's names only.</summary>
    [Fact]
    public async Task A_list_is_asked_with_the_agents_token_page_by_page()
    {
        var first = Prefix + "/y=2026/m=01/d=15/h=15/m=00/PT1H.json";
        var second = Prefix + "/y=2026/m=01/d=15/h=16/m=00/PT1H.json";
        var api = new Api(() => Answer(HttpStatusCode.OK, Listing("page2", (first, 1_200_000))), () => Answer(HttpStatusCode.OK, Listing(null, (second, 600))));
        var token = new Token();

        var blobs = await Service(api, token).ListAsync(Prefix + "/y=2026/m=01/d=15/", 5000, CancellationToken.None);

        Assert.Equal(new[] { (first, 1_200_000L), (second, 600L) }, blobs.Select(b => (b.Name, b.SizeBytes)));
        Assert.Equal(Micros("2026-01-15 16:01:09"), blobs[0].LastModifiedMicros);
        Assert.Equal(new[] { "https://storage.azure.com/.default" }, token.Scopes.Distinct());
        Assert.Equal("https://logsaccount.blob.core.windows.net/insights-logs-postgresqllogs?restype=container&comp=list&prefix="
            + Uri.EscapeDataString(Prefix + "/y=2026/m=01/d=15/") + "&maxresults=5000", api.Sent[0].Url);
        Assert.EndsWith("&marker=page2", api.Sent[1].Url);
        Assert.All(api.Sent, s => Assert.Equal(("Bearer token", ArmAzureStorageLogs.ApiVersion), (s.Auth, s.Version)));
    }

    [Fact]
    public async Task A_list_stops_at_its_most()
    {
        var api = new Api(() => Answer(HttpStatusCode.OK, Listing("more", (Prefix + "/y=2026/m=01/d=15/h=15/m=00/PT1H.json", 10))));

        var blobs = await Service(api).ListAsync(Prefix + "/y=", 1, CancellationToken.None);

        Assert.Single(blobs);
        Assert.Single(api.Sent);
        Assert.EndsWith("&maxresults=1", api.Sent[0].Url);
    }

    /// <summary>A blob is read in a range; its name's '=' is escaped, its '/' kept.</summary>
    [Fact]
    public async Task A_blob_is_read_in_a_range()
    {
        var api = new Api(() => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("0123456789")) });
        var name = Prefix + "/y=2026/m=01/d=15/h=15/m=00/PT1H.json";

        var bytes = await Service(api).ReadAsync(name, 10, 10, CancellationToken.None);

        Assert.Equal("0123456789", Encoding.UTF8.GetString(bytes));
        Assert.Equal("https://logsaccount.blob.core.windows.net/insights-logs-postgresqllogs/resourceId%3D/SUBSCRIPTIONS/"
            + "00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/RG-DATABASES/PROVIDERS/MICROSOFT.DBFORPOSTGRESQL/FLEXIBLESERVERS/"
            + "ORDERS/y%3D2026/m%3D01/d%3D15/h%3D15/m%3D00/PT1H.json", api.Sent[0].Url);
        Assert.Equal("bytes=10-19", api.Sent[0].Range);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, "InvalidRange")]
    [InlineData(HttpStatusCode.NotFound, "BlobNotFound")]
    public async Task A_range_past_the_end_or_a_blob_gone_reads_as_nothing(HttpStatusCode status, string code)
    {
        var bytes = await Service(new Api(() => Answer(status, "", code))).ReadAsync(Prefix + "/y=2026/m=01/d=15/h=15/m=00/PT1H.json", 0, 10, CancellationToken.None);

        Assert.Empty(bytes);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "access denied (AuthorizationPermissionMismatch). The agent's Azure identity needs Storage Blob Data Reader on container insights-logs-postgresqllogs")]
    [InlineData(HttpStatusCode.Forbidden, "AuthorizationFailure", "refused the agent (AuthorizationFailure): most often its network rules")]
    [InlineData(HttpStatusCode.NotFound, "ContainerNotFound", "no container insights-logs-postgresqllogs in storage account logsaccount")]
    [InlineData(HttpStatusCode.Unauthorized, "InvalidAuthenticationInfo", "did not accept the agent's token (InvalidAuthenticationInfo)")]
    [InlineData(HttpStatusCode.InternalServerError, "InternalError", "failed: 500 InternalError")]
    public async Task A_refused_request_says_what_to_change(HttpStatusCode status, string code, string said)
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            Service(new Api(() => Answer(status, "", code))).ListAsync(Prefix + "/y=", 1, CancellationToken.None));

        Assert.Contains(said, ex.Message);
    }

    [Fact]
    public async Task A_busy_account_is_asked_again()
    {
        var api = new Api(() => Answer(HttpStatusCode.ServiceUnavailable, "", "ServerBusy"),
            () => Answer(HttpStatusCode.OK, Listing(null, (Prefix + "/y=2026/m=01/d=15/h=15/m=00/PT1H.json", 10))));
        var waits = new List<TimeSpan>();

        var blobs = await Service(api, waits: waits).ListAsync(Prefix + "/y=", 1, CancellationToken.None);

        Assert.Single(blobs);
        Assert.Single(waits);
    }

    // ---- options and the probe ----

    [Fact]
    public void A_storage_source_is_valid()
    {
        var e = Endpoint();
        e.Options["azure_storage_container"] = "pg-logs";
        e.Options["azure_sign_in"] = "entra";
        e.Options["entra_group_members"] = "graph";
        e.Tls = true;

        Assert.Empty(new PostgresEngine().Validate(e));
        Assert.Equal("cloud", e.Kind);
    }

    [Theory]
    [InlineData("azure_storage_account", "Logs_Account", "options.azure_storage_account: the storage account's name")]
    [InlineData("azure_storage_account", "", "options.azure_storage_account: the storage account's name")]
    [InlineData("azure_storage_container", "Insights", "options.azure_storage_container: the container's name")]
    [InlineData("azure_workspace_id", "11111111-2222-3333-4444-555555555555", "options.azure_workspace_id: only with log_source: azure_log_analytics")]
    [InlineData("log_directory", "/var/log/pg", "options.log_directory: only with log_source: file")]
    public void A_storage_source_says_what_is_wrong(string key, string value, string problem)
    {
        var e = Endpoint();
        e.Options[key] = value;

        Assert.Contains(new PostgresEngine().Validate(e), p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Fact]
    public void Storage_options_belong_to_it_only()
    {
        var e = Endpoint(PostgresEngine.LogSourceAzureLogAnalytics);
        e.Options["azure_storage_account"] = Account;

        Assert.Contains(new PostgresEngine().Validate(e), p => p == "options.azure_storage_account: only with log_source: azure_storage");
    }

    [Theory]
    [InlineData(0, "16:39", "fail", "orders: no blob of its server log in container insights-logs-postgresqllogs in the last day. Send its PostgreSQLLogs category to this storage account with a diagnostic setting")]
    [InlineData(24, "15:20", "fail", "orders: the newest write of its server log in container insights-logs-postgresqllogs is from 2026-01-15 15:20 UTC: nothing has sent it there since")]
    [InlineData(24, "16:39", "ok", "orders: 24 hourly blobs of its server log in container insights-logs-postgresqllogs in the last day, the newest written 2026-01-15 16:39 UTC, the oldest kept from 2026-01-15 11:00 UTC")]
    public void The_probe_says_whether_the_storage_account_receives_the_servers_log(int hours, string newest, string status, string said)
    {
        var check = PgProbeChecks.AzureStorageLogs("orders", AzureStorageNames.DefaultContainer, hours, Micros("2026-01-15 11:00:00"),
            Micros("2026-01-15 " + newest), Micros("2026-01-15 16:40:00"));

        Assert.Equal(("storage_logs", status), (check.Name, check.Status));
        Assert.Contains(said, check.Message);
    }

    /// <summary>The probe reports each server's blobs of the last day, and the oldest kept, without signing in to the server.</summary>
    [Fact]
    public async Task The_probe_reports_the_servers_blobs()
    {
        var rows = AzureRecords.FixtureRows("traffic").Concat(AzureRecords.FixtureRows("odd"));
        var source = new PgSource(Endpoint(), utcNow: () => At("2026-01-15 17:00:00"), storage: BlobsOf(rows));

        var (instances, checks) = await source.AzureLogReportAsync(CancellationToken.None);

        Assert.Equal(Micros("2026-01-15 15:30:02.282"), instances.Single().OldestLogMicros);
        var check = checks.Single();
        Assert.Equal(("storage_logs", "ok"), (check.Name, check.Status));
        Assert.Contains("2 hourly blobs", check.Message);
    }
}
