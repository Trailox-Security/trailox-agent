using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Messaging.EventHubs;
using Trailox.Agent.Config;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.Postgres;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// <c>log_source: azure_event_hub</c>: the events a diagnostic setting streams to an event hub, read from every
/// partition and made the lines of the server log download, end to end from the hub's events to the rows of a window.
/// </summary>
public class AzureEventHubLogsTests
{
    private const string Namespace = "contoso-logs";
    private const string Group = "trailox";
    private static readonly string Id = AzureRecords.OrdersId;
    private static readonly string OtherId = AzureRecords.OrdersId[..AzureRecords.OrdersId.LastIndexOf('/')] + "/BILLING";
    private static readonly DateTime Later = new(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// How long after its record's time each record reaches the hub, by its second: within the 67-128 s measured, and
    /// changing from second to second, so the hub takes them in no order.
    /// </summary>
    private static readonly long[] Delays = { 70_000_000, 128_000_000, 95_000_000, 110_000_000 };

    private static long Micros(string utc) =>
        (DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    private static DateTime At(string utc) => DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture), DateTimeKind.Utc);

    /// <summary>An event hub as the client answers it: partitions of events in the order the hub took them.</summary>
    private sealed class FakeHub : IAzureEventHub
    {
        private readonly SortedDictionary<string, List<AzureHubEvent>> _partitions = new(StringComparer.Ordinal);

        public FakeHub(int partitions = 2)
        {
            for (var i = 0; i < partitions; i++)
            {
                _partitions[i.ToString(CultureInfo.InvariantCulture)] = new List<AzureHubEvent>();
            }
        }

        public int Reads { get; private set; }
        public List<(string Partition, long? From)> Opened { get; } = new();
        public long DroppedBefore { get; set; } = long.MinValue;

        /// <summary>The latest time the hub took an event that was read.</summary>
        public long MaxEnqueuedRead { get; set; } = long.MinValue;

        /// <summary>Called after each event read, with how many were read: to drop events while a window is read.</summary>
        public Action<int>? AfterRead { get; set; }

        /// <summary>One event of these records, taken by the hub at <paramref name="enqueuedMicros"/>.</summary>
        public void Add(string partition, long enqueuedMicros, params string[] records) =>
            AddBody(partition, enqueuedMicros, "{\"records\": [" + string.Join(",", records) + "]}");

        public void AddBody(string partition, long enqueuedMicros, string body)
        {
            var events = _partitions[partition];
            var last = events.Count == 0 ? -1 : events[^1].EnqueuedMicros;
            events.Add(new AzureHubEvent(events.Count, Math.Max(last, enqueuedMicros), Encoding.UTF8.GetBytes(body)));
        }

        private IEnumerable<AzureHubEvent> Kept(string partition) => _partitions[partition].Where(e => e.EnqueuedMicros >= DroppedBefore);

        public Task<IReadOnlyList<AzureHubPartition>> PartitionsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AzureHubPartition>>(_partitions.Keys.Select(id =>
            {
                var kept = Kept(id).ToList();
                var all = _partitions[id];
                // As Azure: a partition that dropped every event it took is empty, and still names its last.
                return kept.Count > 0 ? new AzureHubPartition(id, kept[0].Sequence, kept[^1].Sequence, kept[^1].EnqueuedMicros, false)
                    : all.Count > 0 ? new AzureHubPartition(id, all[^1].Sequence + 1, all[^1].Sequence, all[^1].EnqueuedMicros, true)
                    : new AzureHubPartition(id, -1, -1, 0, true);
            }).ToList());

        public async IAsyncEnumerable<AzureHubEvent> EventsAsync(string partition, long? fromEnqueuedMicros, long lastSequence,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Opened.Add((partition, fromEnqueuedMicros));
            foreach (var e in Kept(partition).Where(e => fromEnqueuedMicros is not { } from || e.EnqueuedMicros > from))
            {
                Reads++;
                MaxEnqueuedRead = Math.Max(MaxEnqueuedRead, e.EnqueuedMicros);
                AfterRead?.Invoke(Reads);
                yield return e;
                if (e.Sequence >= lastSequence)
                {
                    yield break;
                }
            }
            await Task.CompletedTask;
        }
    }

    /// <summary>
    /// The rows, each as its record in an event of its own, taken by the hub a delay after its time that changes with
    /// each second, into the partition of its second: a partition's records are not in the order of their times, nor
    /// are the two partitions'. The records of one second keep the order they were written in, one partition.
    /// </summary>
    private static FakeHub HubOf(IEnumerable<AzureLogRow> rows, string resourceId = AzureRecords.OrdersId, FakeHub? into = null,
        Func<AzureLogRow, long?>? takenAt = null)
    {
        var hub = into ?? new FakeHub();
        var events = rows.Select(row => (Row: row, Second: row.Micros / 1_000_000)).Select(r => (r.Row,
            Partition: (r.Second % 2).ToString(CultureInfo.InvariantCulture),
            At: takenAt?.Invoke(r.Row) ?? r.Row.Micros + Delays[r.Second % Delays.Length]));
        foreach (var e in events.OrderBy(e => e.At))
        {
            hub.Add(e.Partition, e.At, AzureRecords.Record(e.Row, resourceId));
        }
        return hub;
    }

    private static EndpointConfig Endpoint(string source = PostgresEngine.LogSourceAzureEventHub) => new()
    {
        Alias = "orders",
        Engine = "postgres",
        Host = "orders.postgres.database.azure.com",
        Port = 5432,
        Username = "monitor",
        StoreRawQueryText = true,
        Options = source == PostgresEngine.LogSourceAzureEventHub
            ? new Dictionary<string, string>
            {
                ["log_source"] = source,
                ["azure_subscription"] = AzureRecords.Subscription,
                ["azure_resource_group"] = "rg-databases",
                ["azure_server"] = "orders",
                ["azure_event_hub_namespace"] = Namespace,
                ["azure_event_hub_consumer_group"] = Group,
            }
            : new Dictionary<string, string>
            {
                ["log_source"] = source,
                ["azure_subscription"] = AzureRecords.Subscription,
                ["azure_resource_group"] = "rg-databases",
                ["azure_server"] = "orders",
            },
    };

    /// <summary>Log Analytics as the same records' rows, all at once, in order: what the hub reader is held to.</summary>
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

    private static async Task<List<string>> LinesAsync(AzureEventHubLogReader reader, string from, string to)
    {
        var lines = new List<string>();
        await foreach (var line in reader.LinesAsync(Micros(from), Micros(to), TimeOf, CancellationToken.None))
        {
            lines.Add(line.Text);
        }
        return lines;
    }

    private static AzureEventHubLogReader Reader(IAzureEventHub hub, List<TimeSpan>? waits = null,
        int bytesPerSecond = AzureEventHubLogReader.ReadBytesPerSecond, int maxHeldBytes = AzureEventHubLogReader.MaxHeldBytes) =>
        new(hub, Id, AzureEventHubNames.DefaultHub, (wait, _) =>
        {
            waits?.Add(wait);
            return Task.CompletedTask;
        }, bytesPerSecond, maxHeldBytes);

    /// <summary>A row as both sources must give it: as for storage, the hub reader can see a session's sign-in from before the window.</summary>
    private static string Same(JsonElement row, string windowStart)
    {
        var began = PgSessionId.StartMicros(S(row, "session_id"));
        return began < Micros(windowStart) && S(row, "message").StartsWith("disconnection:", StringComparison.Ordinal)
            ? row.GetRawText().Replace("\"application_name\":\"\"", "\"application_name\":null", StringComparison.Ordinal)
            : row.GetRawText();
    }

    /// <summary>
    /// 🔴 The same records read from an event hub and from Log Analytics ship the same rows, though the hub took them in
    ///    no order across two partitions: a window's records are gathered from every partition and put in order.
    /// </summary>
    [Theory]
    [InlineData("traffic", "2026-01-15 15:32:00", "2026-01-15 15:36:00")]
    [InlineData("traffic", "2026-01-15 15:30:00", "2026-01-15 15:39:00")]
    [InlineData("odd", "2026-01-15 16:51:00", "2026-01-15 16:54:00")]
    public async Task A_window_ships_the_same_rows_from_the_hub_as_from_log_analytics(string fixture, string from, string to)
    {
        var rows = AzureRecords.FixtureRows(fixture);
        var logAnalytics = new PgSource(Endpoint(PostgresEngine.LogSourceAzureLogAnalytics), utcNow: () => Later, logAnalytics: new OneQuery(rows));
        var hub = new PgSource(Endpoint(), utcNow: () => Later, eventHub: HubOf(rows));

        var fromRows = await ShippedAsync(logAnalytics, from, to);
        var fromHub = await ShippedAsync(hub, from, to);

        Assert.NotEmpty(fromHub);
        Assert.Equal(fromRows.Select(r => Same(r, from)), fromHub.Select(r => Same(r, from)));
    }

    /// <summary>An event holds several records, of several times, in the order they were written: each is read, in order of its time.</summary>
    [Fact]
    public async Task An_event_of_many_records_is_read_record_by_record_in_order()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var expected = await LinesAsync(Reader(HubOf(rows)), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var hub = new FakeHub();
        foreach (var (batch, i) in rows.Chunk(7).Select((b, i) => (b, i)))
        {
            hub.Add((i % 2).ToString(CultureInfo.InvariantCulture), batch.Max(r => r.Micros) + 90_000_000,
                batch.Select(r => AzureRecords.Record(r, Id)).ToArray());
        }

        Assert.NotEmpty(expected);
        Assert.Equal(expected, await LinesAsync(Reader(hub), "2026-01-15 15:33:00", "2026-01-15 15:35:00"));
    }

    /// <summary>
    /// 🔴 A hub carries every resource that streams to it: another server's records are not read, and not counted as
    ///    unreadable; nor are records of another category.
    /// </summary>
    [Fact]
    public async Task Another_resources_records_in_the_hub_are_not_read_nor_counted()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var expected = await LinesAsync(Reader(HubOf(rows)), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var mixed = HubOf(rows);
        foreach (var row in rows)
        {
            mixed.Add("1", row.Micros + 100_000_000, AzureRecords.Record(row with { Message = row.Message + " elsewhere" }, OtherId),
                AzureRecords.Record(row, Id, "PostgreSQLFlexSessions"));
        }
        var reader = Reader(mixed);

        var lines = await LinesAsync(reader, "2026-01-15 15:33:00", "2026-01-15 15:35:00");

        Assert.NotEmpty(expected);
        Assert.Equal(expected, lines);
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(long.MinValue, long.MaxValue));
    }

    /// <summary>An event that is not <c>{"records": [...]}</c> is counted unreadable once, and the events around it are read.</summary>
    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("{\"records\": {}}")]
    [InlineData("{\"other\": []}")]
    public async Task An_event_that_is_not_records_is_counted_unreadable_once(string body)
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var expected = await LinesAsync(Reader(HubOf(rows)), "2026-01-15 15:33:00", "2026-01-15 15:35:00");
        var hub = new FakeHub(1);
        foreach (var row in rows.OrderBy(r => r.Micros))
        {
            hub.Add("0", row.Micros + 70_000_000, AzureRecords.Record(row, Id));
            if (row == rows[rows.Count / 2])
            {
                hub.AddBody("0", row.Micros + 70_000_000, body);
            }
        }
        var reader = Reader(hub);

        var lines = await LinesAsync(reader, "2026-01-15 15:33:00", "2026-01-15 15:35:00");

        Assert.Equal(expected, lines);
        Assert.Equal(1, reader.Stats.PassedOverIn(long.MinValue, long.MaxValue).Lines);
    }

    /// <summary>The rows as <see cref="HubOf"/> gives them, and one more event in partition 0, taken at <paramref name="takenUtc"/>.</summary>
    private static FakeHub HubWith(IReadOnlyList<AzureLogRow> rows, string takenUtc, string body)
    {
        static long TakenAt(AzureLogRow r) => r.Micros + Delays[r.Micros / 1_000_000 % Delays.Length];
        var taken = Micros(takenUtc);
        var hub = HubOf(rows.Where(r => TakenAt(r) <= taken));
        hub.AddBody("0", taken, body);
        return HubOf(rows.Where(r => TakenAt(r) > taken), into: hub);
    }

    /// <summary>A record of the server that cannot be made a line, written at <paramref name="atUtc"/>.</summary>
    private static string UnreadableRecord(string what, string atUtc)
    {
        var row = AzureRecords.FixtureRows("traffic")[0] with { Ticks = At(atUtc).Ticks };
        switch (what)
        {
            case "no text":
                return AzureRecords.Record(row with { Message = "" }, Id);
            case "no properties":
            case "no time":
                var record = JsonNode.Parse(AzureRecords.Record(row, Id))!.AsObject();
                record.Remove(what == "no time" ? "time" : "properties");
                return record.ToJsonString();
            default:
                return "[1, 2]";
        }
    }

    /// <summary>
    /// 🔴 A record of the server that cannot be made a line counts in the count row's <c>unreadable</c> once, with its
    ///    size in <c>log_bytes</c>, in the window of its time: not also in the windows around it, which read the hub
    ///    from 1 minute 5 s before their start to 3 minutes 5 s past their end, nor again in a look-back. One with no
    ///    time of its own, and an event that is not records, take the time the hub took the event.
    /// </summary>
    [Theory]
    [InlineData("no text", "2026-01-15 15:32:40", "15:31:00")]
    [InlineData("no properties", "2026-01-15 15:32:40", "15:31:00")]
    [InlineData("no time", "2026-01-15 15:32:40", "15:32:00")]
    [InlineData("not records", "2026-01-15 15:31:40", "15:31:00")]
    public async Task An_unreadable_record_counts_once_in_the_window_of_its_time(string what, string takenUtc, string counted)
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var record = UnreadableRecord(what, "2026-01-15 15:31:02");
        var body = what == "not records" ? record : "{\"records\": [" + record + "]}";
        var source = new PgSource(Endpoint(), utcNow: () => Later, eventHub: HubWith(rows, takenUtc, body));
        var plain = new PgSource(Endpoint(), utcNow: () => Later, eventHub: HubOf(rows));
        long size = Encoding.UTF8.GetByteCount(record);
        var added = new List<(string Window, long Unreadable, long LogBytes)>();
        var lookBacks = new List<long>();

        var windows = new[] { "15:30:00", "15:31:00", "15:32:00", "15:33:00", "15:34:00" };
        foreach (var (from, to) in windows.Zip(windows.Skip(1)))
        {
            var expected = await WindowAsync(plain, from, to);
            var all = await WindowAsync(source, from, to);

            Assert.Equal(Shipped(expected), Shipped(all));
            added.Add((from, Count(all, "unreadable") - Count(expected, "unreadable"), Count(all, "log_bytes") - Count(expected, "log_bytes")));
            lookBacks.Add(Count(all, "look_backs"));
        }

        Assert.Equal(windows.SkipLast(1).Select(w => (w, w == counted ? 1L : 0L, w == counted ? size : 0L)), added);
        // The first window looks back for a session's sign-in, and that read reaches the record again.
        Assert.True(lookBacks[0] > 0);

        static async Task<List<JsonElement>> WindowAsync(PgSource source, string from, string to) =>
            await RowsAsync((await source.OpenAsync(Window("2026-01-15 " + from, "2026-01-15 " + to), CancellationToken.None))!);

        static List<string> Shipped(List<JsonElement> rows) => rows.Where(r => S(r, "level") != "summary").Select(r => r.GetRawText()).ToList();

        static long Count(List<JsonElement> rows, string name) =>
            JsonDocument.Parse(S(rows.Single(r => S(r, "level") == "summary"), "message")).RootElement.GetProperty(name).GetInt64();
    }

    /// <summary>
    /// A record passed over is kept by where the hub holds it (its partition, its event, its place in the event): read
    /// again, by a look-back or another stretch, it counts once. Two in one event are two.
    /// </summary>
    [Fact]
    public async Task A_record_read_again_counts_once_and_each_record_of_an_event_counts()
    {
        var record = UnreadableRecord("no text", "2026-01-15 15:31:02");
        var reader = Reader(HubWith(AzureRecords.FixtureRows("traffic"), "2026-01-15 15:32:40", "{\"records\": [" + record + ", " + record + "]}"));

        await LinesAsync(reader, "2026-01-15 15:31:00", "2026-01-15 15:32:00");
        await LinesAsync(reader, "2026-01-15 15:30:00", "2026-01-15 15:31:00");
        await LinesAsync(reader, "2026-01-15 15:31:00", "2026-01-15 15:32:00");

        Assert.Equal((2, 2L * Encoding.UTF8.GetByteCount(record)),
            reader.Stats.PassedOverIn(Micros("2026-01-15 15:31:00"), Micros("2026-01-15 15:32:00")));
        Assert.Equal((0, 0L), reader.Stats.PassedOverIn(Micros("2026-01-15 15:30:00"), Micros("2026-01-15 15:31:00")));
    }

    [Theory]
    [InlineData("2026-01-15 15:32:00", "2026-01-15 15:36:00", "2026-01-15 15:38:00", false)]
    [InlineData("2026-01-15 15:35:00", "2026-01-15 15:40:00", "2026-01-15 15:45:00", false)]
    [InlineData("2026-01-15 15:32:00", "2026-01-15 15:36:00", "2026-01-15 16:37:00", true)]
    public async Task A_recent_window_waits_until_a_record_past_its_end_has_settled(string from, string to, string now, bool read)
    {
        var source = new PgSource(Endpoint(), utcNow: () => At(now), eventHub: HubOf(AzureRecords.FixtureRows("traffic")));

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

    /// <summary>A window is read the moment the record after it that proves it whole was written the settle time ago, not before.</summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    public async Task A_window_is_read_once_its_proof_has_settled(int seconds, bool read)
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        var proof = (await Reader(hub).RecordAtOrAfterAsync(Micros("2026-01-15 15:36:00"), CancellationToken.None))!.Value;
        var now = DateTime.UnixEpoch.AddTicks((proof + AzureEventHubLogReader.SettleMicros) * 10).AddSeconds(seconds);
        var source = new PgSource(Endpoint(), utcNow: () => now, eventHub: hub);

        var open = async () => await RowsAsync((await source.OpenAsync(Window("2026-01-15 15:32:00", "2026-01-15 15:36:00"), CancellationToken.None))!);

        if (read)
        {
            Assert.Contains(await open(), r => S(r, "level") == "summary");
        }
        else
        {
            Assert.True((await Assert.ThrowsAsync<SourceException>(open)).NotYetPublished);
        }
    }

    /// <summary>🔴 No record after a window is never read as an empty window: it waits, and an old one fails and says why.</summary>
    [Fact]
    public async Task An_old_window_with_no_record_after_it_fails_and_says_why()
    {
        var source = new PgSource(Endpoint(), utcNow: () => At("2026-01-15 17:00:00"), eventHub: HubOf(AzureRecords.FixtureRows("traffic")));

        var ex = await Assert.ThrowsAsync<SourceException>(async () =>
            await RowsAsync((await source.OpenAsync(Window("2026-01-15 15:39:00", "2026-01-15 15:40:00"), CancellationToken.None))!));

        Assert.False(ex.NotYetPublished);
        Assert.Contains("no record of orders in event hub insights-logs-postgresqllogs after the window: the server is stopped, or "
            + "nothing streams its PostgreSQLLogs there any more (check its diagnostic setting)", ex.Message);
    }

    /// <summary>
    /// 🔴 A record that reaches the hub late, in the other partition, after a later record has: the window is read only
    ///    once the first record after it was written the settle time ago, so the late one is in it.
    /// </summary>
    [Fact]
    public async Task A_late_record_in_another_partition_is_waited_for()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var late = rows.Last(r => r.Micros < Micros("2026-01-15 15:36:00"));
        var hub = HubOf(rows.Where(r => r != late));
        var proof = (await Reader(hub).RecordAtOrAfterAsync(Micros("2026-01-15 15:36:00"), CancellationToken.None))!.Value;
        DateTime At(long micros) => DateTime.UnixEpoch.AddTicks(micros * 10);
        var early = new PgSource(Endpoint(), utcNow: () => At(proof + AzureEventHubLogReader.SettleMicros - 60_000_000), eventHub: hub);

        var waiting = await Assert.ThrowsAsync<SourceException>(async () =>
            await RowsAsync((await early.OpenAsync(Window("2026-01-15 15:32:00", "2026-01-15 15:36:00"), CancellationToken.None))!));
        Assert.True(waiting.NotYetPublished);

        // The same hub, the late record now taken a second short of the settle time after the proof.
        var arrived = HubOf(rows, takenAt: r => r == late ? proof + AzureEventHubLogReader.SettleMicros - 1_000_000 : null);
        var settled = new PgSource(Endpoint(), utcNow: () => At(proof + AzureEventHubLogReader.SettleMicros + 1_000_000), eventHub: arrived);

        var shipped = await ShippedAsync(settled, "2026-01-15 15:32:00", "2026-01-15 15:36:00");
        var whole = await ShippedAsync(new PgSource(Endpoint(), utcNow: () => Later, eventHub: HubOf(rows)), "2026-01-15 15:32:00", "2026-01-15 15:36:00");

        Assert.Equal(whole.Select(r => r.GetRawText()), shipped.Select(r => r.GetRawText()));
    }

    /// <summary>
    /// 🔴 A hub keeps events for its retention only: a window that begins before the oldest event the hub still holds
    ///    fails as gone, and is never read as the part that is left.
    /// </summary>
    [Fact]
    public async Task A_window_older_than_the_hub_keeps_fails_and_says_why()
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        hub.DroppedBefore = Micros("2026-01-15 15:35:00");
        var source = new PgSource(Endpoint(), utcNow: () => Later, eventHub: hub);

        var ex = await Assert.ThrowsAsync<SourceException>(async () =>
            await RowsAsync((await source.OpenAsync(Window("2026-01-15 15:32:00", "2026-01-15 15:36:00"), CancellationToken.None))!));

        Assert.False(ex.NotYetPublished);
        Assert.Contains("event hub insights-logs-postgresqllogs keeps events from 2026-01-15 15:35:", ex.Message);
        Assert.Contains("the window from 2026-01-15 15:32:00 UTC is no longer there", ex.Message);
    }

    /// <summary>
    /// From when a window can be read: a hub that dropped nothing, from its first event; one that dropped events, from
    /// past the latest that any partition dropped, as a window is checked.
    /// </summary>
    [Fact]
    public async Task The_oldest_kept_is_the_hubs_first_event_or_past_what_it_dropped()
    {
        var hub = new FakeHub(3);
        hub.Add("0", Micros("2026-01-15 10:00:00"), "{}");
        hub.Add("0", Micros("2026-01-15 11:00:00"), "{}");
        hub.Add("1", Micros("2026-01-15 11:30:00"), "{}");
        hub.Add("1", Micros("2026-01-15 12:00:00"), "{}");

        Assert.Equal(Micros("2026-01-15 10:00:00"), await Reader(hub).OldestMicrosAsync(CancellationToken.None));

        hub.DroppedBefore = Micros("2026-01-15 10:30:00");
        Assert.Equal(Micros("2026-01-15 11:00:00") + AzureEventHubLogReader.ReadBeforeMicros, await Reader(hub).OldestMicrosAsync(CancellationToken.None));
        Assert.Null(await Reader(new FakeHub()).OldestMicrosAsync(CancellationToken.None));
    }

    /// <summary>
    /// A window is read from the hub's events of a little before it, and each partition no further than the settle time
    /// past the first record after it: never the whole hub.
    /// </summary>
    [Fact]
    public async Task A_window_reads_the_hubs_events_of_its_stretch_only()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var hub = HubOf(rows);
        foreach (var hour in Enumerable.Range(1, 5))
        {
            hub.Add("0", Micros("2026-01-15 16:00:00") + hour * 3_600_000_000L, AzureRecords.Record(rows[0], OtherId));
        }
        var reader = Reader(hub);
        await reader.RecordAtOrAfterAsync(Micros("2026-01-15 15:34:00"), CancellationToken.None);
        var before = hub.Reads;

        await LinesAsync(reader, "2026-01-15 15:33:00", "2026-01-15 15:34:00");

        Assert.NotEmpty(hub.Opened);
        Assert.All(hub.Opened, o => Assert.True(o.From >= Micros("2026-01-15 15:31:00"), "read from " + o.From));
        Assert.InRange(hub.Reads - before, 1, rows.Count - 1);
        Assert.True(hub.Reads - before < rows.Count, $"{hub.Reads - before} events read for a minute of {rows.Count}");
    }

    /// <summary>
    /// 🔴 Every reader of a hub shares its egress, the SIEM's too: the agent reads no faster than its rate, and waits to
    ///    keep under it.
    /// </summary>
    [Fact]
    public async Task Reads_are_paced_to_the_rate()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var waits = new List<TimeSpan>();
        var reader = Reader(HubOf(rows), waits: waits, bytesPerSecond: 1024);

        await LinesAsync(reader, "2026-01-15 15:30:00", "2026-01-15 15:39:00");

        Assert.NotEmpty(waits);
        Assert.InRange(waits.Max().TotalSeconds, reader.Stats.Bytes / 1024.0 - 2, reader.Stats.Bytes / 1024.0 + 1);
    }

    /// <summary>More of the server's records within the settle time than the agent holds: the window fails and says why.</summary>
    [Fact]
    public async Task A_window_past_the_most_bytes_held_fails()
    {
        var reader = Reader(HubOf(AzureRecords.FixtureRows("traffic")), maxHeldBytes: 10_000);

        var ex = await Assert.ThrowsAsync<SourceException>(() => LinesAsync(reader, "2026-01-15 15:30:00", "2026-01-15 15:39:00"));

        Assert.Contains("more than 10,000 bytes of the server's records written within minutes of each other", ex.Message);
    }

    /// <summary>The most bytes held at once for a window, as the reader counts them, over the records it may hold together.</summary>
    private static long MostHeld(IEnumerable<AzureLogRow> rows, long span) => rows.Max(r => rows
        .Where(o => o.Micros >= r.Micros && o.Micros <= r.Micros + span).Sum(o => (long)AzureEventHubLogReader.HeldBytes(o.Line())));

    /// <summary>
    /// 🔴 A window is never held whole: a record is passed on once every partition has gone more than the settle time past
    ///    it, as no record that old can still come. So the agent holds a few minutes of the server's records, not the
    ///    window's, and gives them in the same order as if it had held them all.
    /// </summary>
    [Fact]
    public async Task A_window_holds_only_the_settle_times_records()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var span = AzureEventHubLogReader.SettleMicros + Delays.Max() + 60_000_000;
        var most = MostHeld(rows, span);
        var inWindow = rows.Where(r => r.Micros >= Micros("2026-01-15 15:30:00") - PgWindowReader.StopMarginMicros)
            .Sum(r => (long)AzureEventHubLogReader.HeldBytes(r.Line()));
        Assert.True(most < inWindow, $"{most} bytes within the span, {inWindow} in the window");
        var whole = await LinesAsync(Reader(HubOf(rows)), "2026-01-15 15:30:00", "2026-01-15 15:39:00");

        var held = await LinesAsync(Reader(HubOf(rows), maxHeldBytes: (int)most), "2026-01-15 15:30:00", "2026-01-15 15:39:00");

        Assert.Equal(whole, held);
    }

    /// <summary>
    /// The server's records after the window are not held: one past its end stops the read, so a busy stretch after the
    /// window needs no room.
    /// </summary>
    [Fact]
    public async Task Records_after_the_window_are_not_held()
    {
        var rows = AzureRecords.FixtureRows("traffic").Where(r => r.Micros < Micros("2026-01-15 15:34:00")).ToList();
        var busy = Enumerable.Range(0, 3000).Select(i => rows[i % rows.Count] with { Ticks = DateTime.UnixEpoch.Ticks
            + (Micros("2026-01-15 15:34:00") + i * 20_000L) * 10 }).ToList();
        var budget = MostHeld(rows, AzureEventHubLogReader.SettleMicros + Delays.Max() + 60_000_000)
            + AzureEventHubLogReader.HeldBytes(busy[0].Line());
        Assert.True(budget < MostHeld(busy, 60_000_000), "the stretch after the window needs more room than the window");
        var whole = await LinesAsync(Reader(HubOf(rows.Concat(busy))), "2026-01-15 15:30:00", "2026-01-15 15:33:00");

        var held = await LinesAsync(Reader(HubOf(rows.Concat(busy)), maxHeldBytes: (int)budget), "2026-01-15 15:30:00", "2026-01-15 15:33:00");

        Assert.Equal(whole, held);
    }

    /// <summary>
    /// 🔴 A record the hub took later than the settle time would come after records the window already gave: the window
    ///    fails and says so, and never gives it out of order or drops it.
    /// </summary>
    [Fact]
    public async Task A_record_later_than_the_settle_time_fails_the_window()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var late = rows.First(r => r.Micros > Micros("2026-01-15 15:32:00"));
        var hub = HubOf(rows, takenAt: r => ReferenceEquals(r, late) ? r.Micros + AzureEventHubLogReader.SettleMicros + 120_000_000 : (long?)null);

        var ex = await Assert.ThrowsAsync<SourceException>(() => LinesAsync(Reader(hub), "2026-01-15 15:30:00", "2026-01-15 15:39:00"));

        Assert.Contains("took a record of the server more than 3 minutes after it was written", ex.Message);
    }

    /// <summary>
    /// 🔴 Retention may drop a window's first events after the window was checked and before they are read: the hub
    ///    then starts the read at its new oldest event. The window fails, and is never read as the part that is left.
    /// </summary>
    [Fact]
    public async Task A_window_whose_start_the_hub_drops_while_it_is_read_fails()
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        var reader = Reader(hub);
        Assert.Null(await reader.KeptFromAsync(CancellationToken.None));
        // The window's first minute reached the hub by 15:36: dropped, the window would start a minute late.
        hub.DroppedBefore = Micros("2026-01-15 15:36:00");

        var ex = await Assert.ThrowsAsync<SourceException>(() => LinesAsync(reader, "2026-01-15 15:34:00", "2026-01-15 15:39:00"));

        Assert.Contains("dropped events of the window to its retention while it was read", ex.Message);
    }

    /// <summary>Events the hub dropped before the window's stretch take nothing from it.</summary>
    [Fact]
    public async Task Events_dropped_before_the_window_take_nothing_from_it()
    {
        var whole = await LinesAsync(Reader(HubOf(AzureRecords.FixtureRows("traffic"))), "2026-01-15 15:34:00", "2026-01-15 15:39:00");
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        hub.DroppedBefore = Micros("2026-01-15 15:32:00");

        Assert.Equal(whole, await LinesAsync(Reader(hub), "2026-01-15 15:34:00", "2026-01-15 15:39:00"));
    }

    /// <summary>A partition that skips events while it is read (they were dropped as the read went) fails the window.</summary>
    [Fact]
    public async Task A_partition_that_skips_events_while_read_fails()
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        hub.AfterRead = n =>
        {
            if (n == 5)
            {
                hub.DroppedBefore = Micros("2026-01-15 15:35:00");
            }
        };

        var ex = await Assert.ThrowsAsync<SourceException>(() => LinesAsync(Reader(hub), "2026-01-15 15:30:00", "2026-01-15 15:39:00"));

        Assert.Contains("skipped events", ex.Message);
    }

    /// <summary>
    /// A look-back (a session's sign-in before the window) reads its own stretch of the hub and the settle time after it,
    /// never on to the record that proved the window ready.
    /// </summary>
    [Fact]
    public async Task A_look_back_reads_its_own_stretch_not_up_to_the_window()
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        var reader = Reader(hub);
        Assert.NotNull(await reader.RecordAtOrAfterAsync(Micros("2026-01-15 15:39:00"), CancellationToken.None));
        hub.MaxEnqueuedRead = long.MinValue;

        await LinesAsync(reader, "2026-01-15 15:30:00", "2026-01-15 15:31:00");

        // Each partition's first event past the read's end is read too: it is how the read knows it is past.
        Assert.InRange(hub.MaxEnqueuedRead, Micros("2026-01-15 15:31:00"),
            Micros("2026-01-15 15:31:00") + PgWindowReader.StopMarginMicros + AzureEventHubLogReader.SettleMicros + 60_000_000);
    }

    /// <summary>
    /// The record that proves a window ready is looked for in the hour after it, and no further: a stopped server never
    /// makes every window read the whole hub after it.
    /// </summary>
    [Fact]
    public async Task A_record_after_a_time_is_looked_for_an_hour_at_most()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var hub = HubOf(rows.Where(r => r.Micros < Micros("2026-01-15 15:35:00")));
        var other = "/SUBSCRIPTIONS/00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/RG/PROVIDERS/MICROSOFT.DBFORPOSTGRESQL/FLEXIBLESERVERS/OTHER";
        for (var minute = 1; minute <= 180; minute++)
        {
            hub.Add((minute % 2).ToString(CultureInfo.InvariantCulture), Micros("2026-01-15 15:40:00") + minute * 60_000_000L,
                AzureRecords.Record(rows[0], other));
        }

        Assert.Null(await Reader(hub).RecordAtOrAfterAsync(Micros("2026-01-15 15:39:00"), CancellationToken.None));
        Assert.InRange(hub.MaxEnqueuedRead, 0, Micros("2026-01-15 15:39:00") + AzureEventHubLogReader.ProofScanMicros + 120_000_000);
    }

    /// <summary>🔴 The agent's receiver never owns a partition and fetches nothing ahead (no owner level, no prefetch).</summary>
    [Fact]
    public void The_receiver_owns_no_partition_and_fetches_nothing_ahead()
    {
        var options = AmqpAzureEventHub.ReceiverOptions();

        Assert.Null(options.OwnerLevel);
        Assert.Equal(0, options.PrefetchCount);
    }

    /// <summary>A partition that dropped every event it took keeps nothing up to its last one.</summary>
    [Fact]
    public async Task A_partition_that_dropped_every_event_keeps_nothing_up_to_its_last()
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        var newest = (await hub.PartitionsAsync(CancellationToken.None)).Max(p => p.LastEnqueuedMicros);
        hub.DroppedBefore = newest + 1;

        Assert.Equal(newest + 1, await Reader(hub).KeptFromAsync(CancellationToken.None));
    }

    // ---- a partition read to its last event ----

    private static AzureHubEvent Event(long sequence) => new(sequence, sequence * 1_000_000, Array.Empty<byte>());

    private static async Task<List<long>> UntilAsync(params AzureHubEvent[][] batches)
    {
        var next = 0;
        var read = new List<long>();
        await foreach (var e in AmqpAzureEventHub.UntilAsync(_ => Task.FromResult<IReadOnlyList<AzureHubEvent>>(
                           next < batches.Length ? batches[next++] : Array.Empty<AzureHubEvent>()), 4, 3, () => "silent", CancellationToken.None))
        {
            read.Add(e.Sequence);
        }
        return read;
    }

    /// <summary>A partition is read up to the last event it held when asked, and no further.</summary>
    [Fact]
    public async Task A_partition_is_read_to_its_last_event_and_no_further() =>
        Assert.Equal(new long[] { 2, 3, 4 }, await UntilAsync(new[] { Event(2), Event(3) }, new[] { Event(4), Event(5) }));

    /// <summary>
    /// 🔴 A wait with no event is not the partition's end while it holds more: a slow answer is waited for, never read as
    ///    the end of the window's records.
    /// </summary>
    [Fact]
    public async Task A_quiet_answer_before_the_last_event_is_waited_through() =>
        Assert.Equal(new long[] { 2, 3, 4 }, await UntilAsync(new[] { Event(2) }, Array.Empty<AzureHubEvent>(), Array.Empty<AzureHubEvent>(),
            new[] { Event(3), Event(4) }));

    /// <summary>A partition that sends nothing for its waits while it holds more fails, and says so: a window never ships part.</summary>
    [Fact]
    public async Task A_partition_that_stays_silent_fails() =>
        Assert.Equal("silent", (await Assert.ThrowsAsync<SourceException>(() => UntilAsync(new[] { Event(2) }))).Message);

    /// <summary>
    /// A record at or after a time, whichever partition holds it: not always the first, since a partition's events hold
    /// records in no order, but no later than the first's delay to the hub allows.
    /// </summary>
    [Theory]
    [InlineData("2026-01-15 15:34:00", true)]
    [InlineData("2026-01-15 15:41:00", false)]
    public async Task A_record_after_a_time_is_found_in_any_partition(string after, bool found)
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var first = rows.Where(r => r.Micros >= Micros(after)).Select(r => (long?)r.Micros).Min();

        var record = await Reader(HubOf(rows)).RecordAtOrAfterAsync(Micros(after), CancellationToken.None);

        if (found)
        {
            Assert.InRange(record!.Value, first!.Value, first.Value + Delays.Max());
        }
        else
        {
            Assert.Null(record);
        }
    }

    /// <summary>A hub that has dropped nothing (every partition still holds its event 0) has lost no window, however new it is.</summary>
    [Fact]
    public async Task A_hub_that_dropped_nothing_keeps_every_window()
    {
        Assert.Null(await Reader(HubOf(AzureRecords.FixtureRows("traffic"))).KeptFromAsync(CancellationToken.None));

        var dropped = HubOf(AzureRecords.FixtureRows("traffic"));
        dropped.DroppedBefore = Micros("2026-01-15 15:35:00");
        Assert.InRange((await Reader(dropped).KeptFromAsync(CancellationToken.None))!.Value, Micros("2026-01-15 15:35:00"), Micros("2026-01-15 15:36:00"));
    }

    // ---- refusals ----

    [Theory]
    [InlineData(EventHubsException.FailureReason.ResourceNotFound, false, "event hub orders-logs, or its consumer group trailox, is not in contoso-logs.servicebus.windows.net")]
    [InlineData(EventHubsException.FailureReason.ConsumerDisconnected, false, "consumer group trailox of event hub orders-logs is held by another reader that owns its partitions")]
    [InlineData(EventHubsException.FailureReason.ServiceCommunicationProblem, false, "cannot reach contoso-logs.servicebus.windows.net on port 5671 (AMQP): open it, or set options.azure_event_hub_transport: websockets")]
    [InlineData(EventHubsException.FailureReason.ServiceCommunicationProblem, true, "cannot reach contoso-logs.servicebus.windows.net on port 443")]
    public void A_refusal_says_what_to_change(EventHubsException.FailureReason reason, bool webSockets, string said)
    {
        var worded = AzureEventHubRefusals.Worded(new EventHubsException(false, "orders-logs", "refused", reason),
            AzureEventHubNames.Host(Namespace), "orders-logs", Group, webSockets);

        Assert.NotNull(worded);
        Assert.Contains(said, worded!.Message);
    }

    /// <summary>🔴 Azure's words when a reader that owns the partitions holds the group: ours is the one refused, never theirs.</summary>
    [Fact]
    public void A_group_held_by_an_owning_reader_says_to_use_a_group_of_its_own()
    {
        var refused = new EventHubsException(false, "orders-logs", "At least one receiver for the endpoint is created with epoch of '0', and so "
            + "non-epoch receiver is not allowed. Either reconnect with a higher epoch, or make sure all epoch receivers are closed or disconnected.",
            EventHubsException.FailureReason.GeneralError);

        var worded = AzureEventHubRefusals.Worded(refused, AzureEventHubNames.Host(Namespace), "orders-logs", Group, false);

        Assert.Contains("give the agent a consumer group of its own", worded!.Message);
    }

    [Fact]
    public void A_missing_role_names_it()
    {
        var worded = AzureEventHubRefusals.Worded(new UnauthorizedAccessException("Unauthorized access. 'Listen' claim(s) are required"),
            AzureEventHubNames.Host(Namespace), "orders-logs", Group, false);

        Assert.Contains("it needs the role Azure Event Hubs Data Receiver on the hub", worded!.Message);
    }

    [Fact]
    public void An_agent_with_no_azure_identity_says_so()
    {
        var worded = AzureEventHubRefusals.Worded(new Azure.Identity.AuthenticationFailedException("no credential"),
            AzureEventHubNames.Host(Namespace), "orders-logs", Group, false);

        Assert.Contains("the agent could not sign in to Azure", worded!.Message);
    }

    [Fact]
    public void A_group_with_too_many_readers_says_to_use_a_group_of_its_own()
    {
        var worded = AzureEventHubRefusals.Worded(new EventHubsException(false, "orders-logs", "too many", EventHubsException.FailureReason.QuotaExceeded),
            AzureEventHubNames.Host(Namespace), "orders-logs", Group, false);

        Assert.Contains("consumer group trailox of event hub orders-logs has as many readers as Azure allows", worded!.Message);
    }

    [Fact]
    public void A_namespace_that_is_not_found_names_the_option()
    {
        var worded = AzureEventHubRefusals.Worded(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound),
            AzureEventHubNames.Host(Namespace), "orders-logs", Group, false);

        Assert.Contains("no host contoso-logs.servicebus.windows.net: check options.azure_event_hub_namespace", worded!.Message);
    }

    [Fact]
    public void An_unknown_error_is_reported_as_it_came() =>
        Assert.Null(AzureEventHubRefusals.Worded(new InvalidOperationException("x"), "h", "orders-logs", Group, false));

    // ---- options and the probe ----

    [Fact]
    public void An_event_hub_source_is_valid()
    {
        var e = Endpoint();
        e.Options["azure_event_hub"] = "orders-logs";
        e.Options["azure_event_hub_transport"] = "websockets";
        e.Options["azure_event_hub_read_kb_per_second"] = "256";
        e.Options["azure_sign_in"] = "entra";
        e.Tls = true;

        Assert.Empty(new PostgresEngine().Validate(e));
        Assert.Equal("cloud", e.Kind);
    }

    [Theory]
    [InlineData("contoso-logs.servicebus.windows.net")]
    [InlineData("$Default")]
    public void A_namespace_may_be_its_host_and_the_group_its_default(string value)
    {
        var e = Endpoint();
        e.Options[value.StartsWith('$') ? "azure_event_hub_consumer_group" : "azure_event_hub_namespace"] = value;

        Assert.Empty(new PostgresEngine().Validate(e));
    }

    [Theory]
    [InlineData("azure_event_hub_namespace", "", "options.azure_event_hub_namespace: the Event Hubs namespace")]
    [InlineData("azure_event_hub_namespace", "logs", "options.azure_event_hub_namespace: the Event Hubs namespace")]
    [InlineData("azure_event_hub_namespace", "https://contoso-logs.servicebus.windows.net/", "options.azure_event_hub_namespace: the Event Hubs namespace")]
    [InlineData("azure_event_hub", "pg logs", "options.azure_event_hub: the event hub's name")]
    [InlineData("azure_event_hub_consumer_group", "", "options.azure_event_hub_consumer_group: the consumer group made for the agent")]
    [InlineData("azure_event_hub_consumer_group", "a/b", "options.azure_event_hub_consumer_group: the consumer group made for the agent")]
    [InlineData("azure_event_hub_transport", "kafka", "options.azure_event_hub_transport: amqp (port 5671, the default) or websockets (port 443)")]
    [InlineData("azure_event_hub_read_kb_per_second", "10", "options.azure_event_hub_read_kb_per_second: how fast the agent reads the hub")]
    [InlineData("azure_event_hub_read_kb_per_second", "-1", "options.azure_event_hub_read_kb_per_second: how fast the agent reads the hub")]
    [InlineData("azure_storage_account", "logsaccount", "options.azure_storage_account: only with log_source: azure_storage")]
    [InlineData("azure_workspace_id", "11111111-2222-3333-4444-555555555555", "options.azure_workspace_id: only with log_source: azure_log_analytics")]
    public void An_event_hub_source_says_what_is_wrong(string key, string value, string problem)
    {
        var e = Endpoint();
        e.Options[key] = value;

        Assert.Contains(new PostgresEngine().Validate(e), p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(PostgresEngine.LogSourceAzureStorage)]
    [InlineData(PostgresEngine.LogSourceAzureLogAnalytics)]
    [InlineData(PostgresEngine.LogSourceAzureFiles)]
    public void Event_hub_options_belong_to_it_only(string source)
    {
        var e = Endpoint(source);
        e.Options["azure_event_hub_namespace"] = Namespace;

        Assert.Contains(new PostgresEngine().Validate(e), p => p == "options.azure_event_hub_namespace: only with log_source: azure_event_hub");
    }

    [Theory]
    [InlineData(0, null, true, "fail", "orders: event hub insights-logs-postgresqllogs in contoso-logs.servicebus.windows.net holds no event")]
    [InlineData(2, null, true, "fail", "orders: no record of the server in event hub insights-logs-postgresqllogs in the last 15 minutes")]
    [InlineData(2, null, false, "warn", "orders: no record of the server in the first 16 MB of event hub insights-logs-postgresqllogs's last 15 minutes")]
    [InlineData(2, "2026-01-15 16:31:12", true, "ok", "orders: its server log reaches event hub insights-logs-postgresqllogs (a record of 2026-01-15 16:31 UTC), read in consumer group trailox across 2 partitions; the hub holds events from 2026-01-14 16:40 UTC (1 days)")]
    public void The_probe_says_whether_the_hub_receives_the_servers_log(int partitions, string? record, bool searchedAll, string status, string said)
    {
        var check = PgProbeChecks.AzureEventHub("orders", AzureEventHubNames.Host(Namespace), AzureEventHubNames.DefaultHub, Group, partitions,
            record == null ? null : Micros(record), searchedAll, Micros("2026-01-14 16:40:00"), partitions == 0 ? 0 : Micros("2026-01-15 16:39:00"),
            Micros("2026-01-15 16:40:00"));

        Assert.Equal(("event_hub", status), (check.Name, check.Status));
        Assert.Contains(said, check.Message);
    }

    /// <summary>The probe reports the server's records of the last minutes, and the oldest the hub keeps, without signing in.</summary>
    [Fact]
    public async Task The_probe_reports_the_servers_records_in_the_hub()
    {
        var rows = AzureRecords.FixtureRows("traffic");
        var source = new PgSource(Endpoint(), utcNow: () => At("2026-01-15 15:45:00"), eventHub: HubOf(rows));

        var (instances, checks) = await source.AzureLogReportAsync(CancellationToken.None);

        var check = checks.Single();
        Assert.Equal(("event_hub", "ok"), (check.Name, check.Status));
        Assert.Contains("its server log reaches event hub insights-logs-postgresqllogs (a record of 2026-01-15 15:3", check.Message);
        Assert.True(instances.Single().OldestLogMicros > 0);
    }

    /// <summary>The probe stops at the first record of the server it finds: it reads a busy hub's events no longer than that.</summary>
    [Fact]
    public async Task The_probe_stops_at_the_first_record_it_finds()
    {
        var hub = HubOf(AzureRecords.FixtureRows("traffic"));
        var reader = Reader(hub);

        var (_, found, searchedAll, _) = await reader.RecentAsync(Micros("2026-01-15 15:30:00"), CancellationToken.None);

        Assert.NotNull(found);
        Assert.True(searchedAll);
        Assert.InRange(hub.Reads, 1, 4);
    }

    /// <summary>A hub of other resources' events is read up to the probe's most bytes, then the probe says it read only so far.</summary>
    [Fact]
    public async Task The_probe_reads_a_busy_hub_up_to_its_most_bytes()
    {
        var hub = new FakeHub();
        var other = "/SUBSCRIPTIONS/00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/RG/PROVIDERS/MICROSOFT.DBFORPOSTGRESQL/FLEXIBLESERVERS/OTHER";
        var record = AzureRecords.Record(AzureRecords.FixtureRows("traffic")[0], other);
        var big = string.Join(",", Enumerable.Repeat(record, 1_000_000 / record.Length));
        for (var i = 0; i < 40; i++)
        {
            hub.Add((i % 2).ToString(CultureInfo.InvariantCulture), Micros("2026-01-15 15:31:00") + i * 1_000_000L, big);
        }

        var (_, found, searchedAll, _) = await Reader(hub).RecentAsync(Micros("2026-01-15 15:30:00"), CancellationToken.None);

        Assert.Null(found);
        Assert.False(searchedAll);
        Assert.InRange(hub.Reads, 16, 20);
    }
}
