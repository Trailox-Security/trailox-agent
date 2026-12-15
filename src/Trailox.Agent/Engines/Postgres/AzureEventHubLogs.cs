using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>One partition of an event hub, as its properties stand when asked.</summary>
public sealed record AzureHubPartition(string Id, long BeginningSequence, long LastSequence, long LastEnqueuedMicros, bool IsEmpty);

/// <summary>One event of a partition: its number in the partition, when the hub took it, and its body.</summary>
public sealed record AzureHubEvent(long Sequence, long EnqueuedMicros, ReadOnlyMemory<byte> Body);

/// <summary>The reads the agent makes for <c>log_source: azure_event_hub</c>. A seam, so tests run without Azure.</summary>
public interface IAzureEventHub
{
    Task<IReadOnlyList<AzureHubPartition>> PartitionsAsync(CancellationToken ct);

    /// <summary>
    /// The partition's events in order, from the first the hub took after <paramref name="fromEnqueuedMicros"/> (from its
    /// oldest kept, with null), up to and including event <paramref name="lastSequence"/>. The caller asks only where the
    /// partition holds an event after that time, up to that one.
    /// </summary>
    IAsyncEnumerable<AzureHubEvent> EventsAsync(string partition, long? fromEnqueuedMicros, long lastSequence, CancellationToken ct);
}

/// <summary>The names of <c>log_source: azure_event_hub</c>.</summary>
public static class AzureEventHubNames
{
    /// <summary>The hub a diagnostic setting makes for <c>PostgreSQLLogs</c> when it names none (Azure's name).</summary>
    public const string DefaultHub = "insights-logs-postgresqllogs";

    public const string DefaultConsumerGroup = "$Default";

    /// <summary>The namespace's host: its name with Azure's public suffix, or the host as given.</summary>
    public static string Host(string ns) => ns.Contains('.', StringComparison.Ordinal) ? ns : ns + ".servicebus.windows.net";

    /// <summary>A namespace's name (6-50: a letter first, letters, digits and '-', no '-' last), or its host.</summary>
    public static readonly Regex Namespace = new(@"^[A-Za-z][A-Za-z0-9-]{4,48}[A-Za-z0-9](\.servicebus\.windows\.net)?\z",
        RegexOptions.CultureInvariant);

    /// <summary>An event hub's name (1-256: letters, digits, '.', '-' and '_', a letter or digit first and last).</summary>
    public static readonly Regex Hub = new(@"^[A-Za-z0-9]([A-Za-z0-9._-]{0,254}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant);

    /// <summary>A consumer group's name ($Default, or 1-50 letters, digits, '.', '-' and '_').</summary>
    public static readonly Regex ConsumerGroup = new(@"^(\$Default|[A-Za-z0-9][A-Za-z0-9._-]{0,49})\z", RegexOptions.CultureInvariant);
}

/// <summary>
/// An event hub, read through Microsoft's client (AMQP on 5671, or AMQP over WebSockets on 443) as the agent's own Azure
/// identity (<see cref="ArmAzureLogFiles.Credential"/>), in one consumer group.
/// </summary>
/// <remarks>
/// 🔴 A READER WITH NO OWNER LEVEL ONLY. A reader that owns a partition (an "epoch" reader, as a SIEM's connector often is)
///    refuses ours in its consumer group: Azure answers "non-epoch receiver is not allowed" (measured), so ours can never
///    take a partition from it. Reading consumes nothing and keeps no checkpoint. It needs the role Azure Event Hubs Data
///    Receiver on the hub, and no key.
/// </remarks>
public sealed class AmqpAzureEventHub : IAzureEventHub
{
    /// <summary>
    /// Events asked for at once; nothing is fetched ahead (<c>PrefetchCount</c> 0), so a read stops where it stops. A
    /// window keeps a receiver open on every partition and holds one answer of each: 2 events of at most 1 MB, so 64 MB
    /// on the 32 partitions a Standard hub can have.
    /// </summary>
    internal const int BatchEvents = 2;

    /// <summary>How long a read waits for an event before it takes the partition's end as reached.</summary>
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static readonly EventHubsRetryOptions Retry = new()
    {
        Mode = EventHubsRetryMode.Exponential,
        MaximumRetries = 3,
        TryTimeout = TimeSpan.FromSeconds(60),
    };

    private readonly string _host;
    private readonly string _hub;
    private readonly string _group;
    private readonly bool _webSockets;
    private readonly TokenCredential _credential;
    private EventHubConnection? _connection;
    private EventHubConsumerClient? _client;

    public AmqpAzureEventHub(string ns, string hub, string consumerGroup, bool webSockets, TokenCredential? credential = null)
    {
        _host = AzureEventHubNames.Host(ns);
        _hub = hub;
        _group = consumerGroup;
        _webSockets = webSockets;
        _credential = credential ?? ArmAzureLogFiles.Credential();
    }

    /// <summary>
    /// One connection for the agent's life, shared by every read: the client opens it when first used and opens it again
    /// when the namespace closes it idle. A receiver made on it does not close it.
    /// </summary>
    private EventHubConnection Connection => _connection ??= new EventHubConnection(_host, _hub, _credential,
        new EventHubConnectionOptions { TransportType = _webSockets ? EventHubsTransportType.AmqpWebSockets : EventHubsTransportType.AmqpTcp });

    private EventHubConsumerClient Client => _client ??= new EventHubConsumerClient(_group, Connection,
        new EventHubConsumerClientOptions { RetryOptions = Retry });

    public async Task<IReadOnlyList<AzureHubPartition>> PartitionsAsync(CancellationToken ct)
    {
        try
        {
            var partitions = new List<AzureHubPartition>();
            foreach (var id in await Client.GetPartitionIdsAsync(ct))
            {
                var p = await Client.GetPartitionPropertiesAsync(id, ct);
                partitions.Add(new AzureHubPartition(id, p.BeginningSequenceNumber, p.LastEnqueuedSequenceNumber, Micros(p.LastEnqueuedTime),
                    p.IsEmpty));
            }
            return partitions;
        }
        catch (Exception ex) when (AzureEventHubRefusals.Worded(ex, _host, _hub, _group, _webSockets) is { } worded)
        {
            throw worded;
        }
    }

    public async IAsyncEnumerable<AzureHubEvent> EventsAsync(string partition, long? fromEnqueuedMicros, long lastSequence,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var position = fromEnqueuedMicros is { } from
            ? EventPosition.FromEnqueuedTime(new DateTimeOffset(DateTime.UnixEpoch.AddTicks(from * 10)))
            : EventPosition.Earliest;
        await using var receiver = new PartitionReceiver(_group, partition, position, Connection, ReceiverOptions());
        async Task<IReadOnlyList<AzureHubEvent>> NextAsync(CancellationToken token)
        {
            try
            {
                return (await receiver.ReceiveBatchAsync(BatchEvents, Wait, token))
                    .Select(e => new AzureHubEvent(e.SequenceNumber, Micros(e.EnqueuedTime), e.EventBody.ToMemory())).ToList();
            }
            catch (Exception ex) when (AzureEventHubRefusals.Worded(ex, _host, _hub, _group, _webSockets) is { } worded)
            {
                throw worded;
            }
        }
        string Silent() => $"event hub {_hub} in {_host} sent no event of partition {partition} for "
            + $"{(Wait * QuietBatches).TotalSeconds:0} s, though it holds more: the window is read again later";
        await foreach (var e in UntilAsync(NextAsync, lastSequence, QuietBatches, Silent, ct))
        {
            yield return e;
        }
    }

    /// <summary>
    /// 🔴 No owner level: the receiver never owns a partition, so it never takes one from another reader. Nothing fetched
    ///    ahead.
    /// </summary>
    internal static PartitionReceiverOptions ReceiverOptions() => new() { OwnerLevel = null, PrefetchCount = 0, RetryOptions = Retry };

    /// <summary>How many waits with no event a read takes before it fails.</summary>
    internal const int QuietBatches = 6;

    /// <summary>
    /// A partition's events from its batches, up to and including event <paramref name="lastSequence"/>, which the caller
    /// knows the partition holds: a wait with no event is waited through, and <paramref name="quietBatches"/> of them in a
    /// row fail, so a slow partition never ends a window's records early.
    /// </summary>
    internal static async IAsyncEnumerable<AzureHubEvent> UntilAsync(Func<CancellationToken, Task<IReadOnlyList<AzureHubEvent>>> nextBatch,
        long lastSequence, int quietBatches, Func<string> silent, [EnumeratorCancellation] CancellationToken ct)
    {
        var quiet = 0;
        while (true)
        {
            var batch = await nextBatch(ct);
            if (batch.Count == 0)
            {
                // The partition held event lastSequence when asked: a wait with none is a slow answer, not its end.
                if (++quiet >= quietBatches)
                {
                    throw new SourceException(silent());
                }
                continue;
            }
            quiet = 0;
            foreach (var e in batch)
            {
                yield return e;
                if (e.Sequence >= lastSequence)
                {
                    yield break;
                }
            }
        }
    }

    private static long Micros(DateTimeOffset at) => (at.UtcTicks - DateTime.UnixEpoch.Ticks) / 10;
}

/// <summary>What the hub's refusals mean, in the words a customer acts on.</summary>
public static class AzureEventHubRefusals
{
    /// <summary>A refusal worded, or null for an error the agent reports as it came.</summary>
    public static SourceException? Worded(Exception ex, string host, string hub, string group, bool webSockets) => ex switch
    {
        AuthenticationFailedException => new SourceException("the agent could not sign in to Azure: give it an Azure identity "
            + "(a managed identity, or AZURE_TENANT_ID, AZURE_CLIENT_ID and AZURE_CLIENT_SECRET in its environment)"),
        UnauthorizedAccessException => new SourceException($"the agent's Azure identity may not read event hub {hub} in {host}: "
            + "it needs the role Azure Event Hubs Data Receiver on the hub (or its namespace)"),
        EventHubsException { Reason: EventHubsException.FailureReason.ResourceNotFound } => new SourceException(
            $"event hub {hub}, or its consumer group {group}, is not in {host}: check options.azure_event_hub and "
            + "options.azure_event_hub_consumer_group"),
        EventHubsException e when e.Reason == EventHubsException.FailureReason.ConsumerDisconnected
            || e.Message.Contains("non-epoch receiver is not allowed", StringComparison.OrdinalIgnoreCase) => new SourceException(
            $"consumer group {group} of event hub {hub} is held by another reader that owns its partitions (a SIEM's connector "
            + "often does), and the agent never takes them: give the agent a consumer group of its own"),
        EventHubsException { Reason: EventHubsException.FailureReason.QuotaExceeded } => new SourceException(
            $"consumer group {group} of event hub {hub} has as many readers as Azure allows: give the agent a consumer group of its own"),
        SocketException { SocketErrorCode: SocketError.HostNotFound } => new SourceException(
            $"no host {host}: check options.azure_event_hub_namespace"),
        EventHubsException { Reason: EventHubsException.FailureReason.ServiceCommunicationProblem } or SocketException
            => new SourceException(webSockets
                ? $"cannot reach {host} on port 443: the namespace's network rules or a firewall stop the agent"
                : $"cannot reach {host} on port 5671 (AMQP): open it, or set options.azure_event_hub_transport: websockets "
                    + "to use port 443"),
        EventHubsException { IsTransient: true } => new SourceException($"event hub {hub} in {host} is busy: {ex.Message}"),
        _ => null,
    };
}

/// <summary>
/// The lines of one server's log for a stretch of time, read from an event hub a diagnostic setting streams
/// <c>PostgreSQLLogs</c> to. Each event is <c>{"records": [...]}</c>, each record the one a storage account holds as a
/// line (<see cref="AzureDiagnosticRecord"/>); the hub takes records in no order across its partitions, so a window's
/// records of the server are gathered from every partition and put in order of their time.
/// </summary>
/// <remarks>
/// A hub holds what every resource that streams to it sends: a window reads the hub's events of its stretch, whoever's,
/// and keeps the server's. Each instance (the primary, each replica) reads them again. Reads are paced to
/// <see cref="ReadBytesPerSecond"/>: every reader of the hub shares its egress, the SIEM's too.
/// </remarks>
public sealed class AzureEventHubLogReader : IAzureLog
{
    /// <summary>
    /// How long ago a record of the server after a window must have been written before the window is read, and how far
    /// past that record's time the hub is read: every line written before it has reached the hub by then.
    /// </summary>
    /// <remarks>
    /// Measured on a Standard hub (327 records in 17 events over 31 minutes, two partitions): an event about once a minute
    /// holding the minute before, in the order written; the hub took each record 67 to 128 s after it was written. As for
    /// a storage account (67 to 145 s, StorageSettleMicros), 3 minutes.
    /// </remarks>
    internal const long SettleMicros = 180_000_000;

    /// <summary>A window reads events the hub took from this long before it: the record's clock and the hub's differ.</summary>
    internal const long ClockMarginMicros = 60_000_000;

    /// <summary>
    /// How long before a window's start its read begins (the window reader's stop margin and the clock margin): a hub that
    /// keeps events from no earlier than that cannot give the window whole.
    /// </summary>
    internal const long ReadBeforeMicros = PgWindowReader.StopMarginMicros + ClockMarginMicros;

    /// <summary>
    /// The most bytes of the server's lines held at once to be put in order, about the settle time's and a minute's: past
    /// it, the window fails. 128 MB holds about 350 lines a second of 300 bytes.
    /// </summary>
    public const int MaxHeldBytes = 128 * 1024 * 1024;

    /// <summary>What a line costs held: its UTF-8 bytes and the record that holds them.</summary>
    internal static int HeldBytes(string line) => Encoding.UTF8.GetByteCount(line) + 64;

    /// <summary>
    /// How far past a time the hub is read for a record of the server after it: an hour, the time after which a window
    /// with none after it fails (PgSource.StorageSettled), and the settle time. A stopped server so never makes each
    /// window read the whole hub after it.
    /// </summary>
    internal const long ProofScanMicros = 3_600_000_000 + SettleMicros;

    /// <summary>The most bytes the probe reads looking for a record of the server: a busy hub is not read whole.</summary>
    internal const int ProbeBytes = 16 * 1024 * 1024;

    /// <summary>The default read rate: a quarter of the 2 MB/s one throughput unit gives out to all the hub's readers.</summary>
    public const int ReadBytesPerSecond = 512 * 1024;

    private const string Lines = AzureDiagnosticRecord.Category;

    private readonly IAzureEventHub _hub;
    private readonly string _resourceId;
    private readonly string _hubName;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _bytesPerSecond;
    private readonly int _maxHeldBytes;
    private DateTime _nextRead = DateTime.MinValue;

    public AzureEventHubLogReader(IAzureEventHub hub, string resourceId, string hubName, Func<TimeSpan, CancellationToken, Task>? delay = null,
        int bytesPerSecond = ReadBytesPerSecond, int maxHeldBytes = MaxHeldBytes)
    {
        _hub = hub;
        _resourceId = resourceId;
        _hubName = hubName;
        _delay = delay ?? Task.Delay;
        _bytesPerSecond = Math.Max(1024, bytesPerSecond);
        _maxHeldBytes = maxHeldBytes;
    }

    public AzureReadStats Stats { get; } = new();

    /// <summary>
    /// From when a window can be read, as a window is checked (<see cref="KeptFromAsync"/>): past what the hub dropped to
    /// its retention, or, when it has dropped nothing, its first event. Null when it holds none.
    /// </summary>
    public async Task<long?> OldestMicrosAsync(CancellationToken ct)
    {
        if (await KeptFromAsync(ct) is { } kept)
        {
            return kept + ReadBeforeMicros;
        }
        long? oldest = null;
        foreach (var partition in (await _hub.PartitionsAsync(ct)).Where(p => !p.IsEmpty))
        {
            await foreach (var e in _hub.EventsAsync(partition.Id, null, partition.BeginningSequence, ct))
            {
                oldest = Math.Min(oldest ?? long.MaxValue, e.EnqueuedMicros);
                break;
            }
        }
        return oldest;
    }

    /// <summary>
    /// From when the hub still holds what it was sent, where it has dropped events to its retention: the latest, across
    /// the partitions that have dropped any, of each one's oldest kept. Null when no partition has dropped an event: a
    /// partition numbers its events from 0, so one whose oldest kept is event 0 has lost nothing, however recent it is.
    /// </summary>
    public async Task<long?> KeptFromAsync(CancellationToken ct)
    {
        long? from = null;
        foreach (var partition in await _hub.PartitionsAsync(ct))
        {
            if (partition.IsEmpty)
            {
                // Everything it took is gone: nothing up to its last event is left.
                if (partition.LastSequence >= 0)
                {
                    from = Math.Max(from ?? long.MinValue, partition.LastEnqueuedMicros + 1);
                }
                continue;
            }
            if (partition.BeginningSequence == 0)
            {
                continue;
            }
            await foreach (var e in _hub.EventsAsync(partition.Id, null, partition.BeginningSequence, ct))
            {
                from = Math.Max(from ?? long.MinValue, e.EnqueuedMicros);
                break;
            }
        }
        return from;
    }

    /// <summary>
    /// For the probe: the partitions, and the time of a record of the server the hub took from <paramref name="fromMicros"/>
    /// on. The read stops at the first one, and at <see cref="ProbeBytes"/>: SearchedAll says whether it read the whole stretch.
    /// </summary>
    public async Task<(IReadOnlyList<AzureHubPartition> Partitions, long? Found, bool SearchedAll, long NewestEnqueuedMicros)> RecentAsync(
        long fromMicros, CancellationToken ct)
    {
        var partitions = await _hub.PartitionsAsync(ct);
        var newest = partitions.Where(p => !p.IsEmpty).Select(p => p.LastEnqueuedMicros).DefaultIfEmpty(0).Max();
        var bytes = 0L;
        foreach (var partition in partitions.Where(p => !p.IsEmpty && p.LastEnqueuedMicros > fromMicros))
        {
            await foreach (var e in EventsAsync(partition, fromMicros, ct))
            {
                if (RecordsOf(e).Where(r => r.Kind == AzureDiagnosticRecord.Kind.Row).Select(r => (long?)r.Row!.Micros).Min() is { } at)
                {
                    return (partitions, at, true, newest);
                }
                bytes += e.Body.Length;
                if (bytes >= ProbeBytes)
                {
                    return (partitions, null, false, newest);
                }
            }
        }
        return (partitions, null, true, newest);
    }

    /// <summary>
    /// The time of a record of the server at or after <paramref name="micros"/>: in each partition, the earliest record of
    /// the first event that holds one, and the earliest of those. Null when the hub took none in the
    /// <see cref="ProofScanMicros"/> after the time.
    /// </summary>
    /// <remarks>
    /// Not always the first record after the time: the hub takes records in no order, so a later event of a partition can
    /// hold an earlier one. Any record after a window proves the window whole once it has settled, a later one only later.
    /// </remarks>
    public async Task<long?> RecordAtOrAfterAsync(long micros, CancellationToken ct)
    {
        long? first = null;
        foreach (var partition in (await _hub.PartitionsAsync(ct)).Where(p => !p.IsEmpty && p.LastEnqueuedMicros >= micros))
        {
            await foreach (var e in EventsAsync(partition, micros - ClockMarginMicros, ct))
            {
                if ((first is { } found && e.EnqueuedMicros > found + SettleMicros) || e.EnqueuedMicros > micros + ProofScanMicros)
                {
                    break;
                }
                var here = RecordsOf(e).Where(r => r.Kind == AzureDiagnosticRecord.Kind.Row && r.Row!.Micros >= micros)
                    .Select(r => (long?)r.Row!.Micros).Min();
                if (here is { } at)
                {
                    first = Math.Min(first ?? long.MaxValue, at);
                    break;
                }
            }
        }
        return first;
    }

    /// <summary>
    /// The lines of a stretch in order of their time. Every partition is read at once, its events in the order the hub
    /// took them, and the partitions merged so: a record is passed on once every partition has gone more than
    /// <see cref="SettleMicros"/> past it, since no record that old can still come (the rule the window's readiness rests
    /// on). So a few minutes of the server's records are held, never the stretch's, and of those after the stretch only
    /// the first, which ends it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The hub is read up to the settle time past the stretch's end: every record of the stretch is there by then. A
    /// look-back (a session's sign-in before the window) so reads its own stretch only.
    /// </para>
    /// <para>
    /// 🔴 NEVER A PART AS THE WHOLE. The read fails, and gives nothing of the rest, when the hub dropped events of the
    ///    stretch to its retention after the window was checked (a partition's first event read is not the one after
    ///    its oldest kept, or its events skip a number), and when a record came later than the settle time, after
    ///    records the stretch already gave.
    /// </para>
    /// </remarks>
    public async IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var margin = PgWindowReader.StopMarginMicros;
        var keepFrom = fromMicros - margin;
        var stopAt = toMicros + margin;
        var readFrom = fromMicros - ReadBeforeMicros;
        var readTo = stopAt + SettleMicros;
        var heads = new List<(string Partition, IAsyncEnumerator<AzureHubEvent> Events)>();
        try
        {
            var firsts = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var partition in (await _hub.PartitionsAsync(ct)).Where(p => !p.IsEmpty && p.LastEnqueuedMicros > readFrom))
            {
                Stats.Read(partition.Id);
                var events = EventsAsync(partition, readFrom, ct).GetAsyncEnumerator(ct);
                heads.Add((partition.Id, events));
                if (await events.MoveNextAsync())
                {
                    firsts[partition.Id] = events.Current.Sequence;
                }
                if (!firsts.ContainsKey(partition.Id) || events.Current.EnqueuedMicros > readTo)
                {
                    await events.DisposeAsync();
                    heads.RemoveAt(heads.Count - 1);
                }
            }
            await CheckNothingDroppedAsync(firsts, ct);
            var held = new PriorityQueue<Held, Held>(HeldOrder.Instance);
            var heldBytes = 0L;
            Held? after = null;
            var given = long.MinValue;
            while (heads.Count > 0)
            {
                var first = 0;
                for (var i = 1; i < heads.Count; i++)
                {
                    if (heads[i].Events.Current.EnqueuedMicros < heads[first].Events.Current.EnqueuedMicros)
                    {
                        first = i;
                    }
                }
                var (partition, events) = heads[first];
                var e = events.Current;
                var records = RecordsOf(e);
                for (var index = 0; index < records.Count; index++)
                {
                    var (kind, row, atMicros, bytes) = records[index];
                    if (kind == AzureDiagnosticRecord.Kind.Unreadable)
                    {
                        // Kept by where the hub holds it, so a look-back or the next window reading it again adds nothing.
                        // With no time of its own it takes the hub's for its event: every read of the event gives the same.
                        var where = partition + "/" + e.Sequence.ToString(CultureInfo.InvariantCulture);
                        Stats.PassedOver(where, index, atMicros ?? e.EnqueuedMicros, bytes);
                        continue;
                    }
                    if (kind != AzureDiagnosticRecord.Kind.Row || row!.Micros < keepFrom)
                    {
                        continue;
                    }
                    if (row.Micros < given)
                    {
                        throw new SourceException($"event hub {_hubName} took a record of the server more than {SettleMicros / 60_000_000} "
                            + $"minutes after it was written (written {Utc(row.Micros)}, taken {Utc(e.EnqueuedMicros)}): the window is not "
                            + "read in part");
                    }
                    var item = new Held(row.Micros, e.EnqueuedMicros, partition, e.Sequence, index, Encoding.UTF8.GetBytes(row.Line()));
                    if (row.Micros > stopAt)
                    {
                        // Only the first record after the stretch is given, and it ends the read: the rest need no room.
                        if (after is not { } kept || InOrder(item, kept) < 0)
                        {
                            after = item;
                        }
                        continue;
                    }
                    held.Enqueue(item, item);
                    heldBytes += item.Line.Length + 64;
                }
                if (heldBytes > _maxHeldBytes)
                {
                    throw new SourceException($"event hub {_hubName} holds more than {_maxHeldBytes:N0} bytes of the server's records written "
                        + "within minutes of each other: the agent does not hold more in memory to put them in order");
                }
                if (!await NextAsync(events, readTo))
                {
                    await events.DisposeAsync();
                    heads.RemoveAt(first);
                }
                var passed = heads.Count == 0 ? long.MaxValue : heads.Min(h => h.Events.Current.EnqueuedMicros) - SettleMicros;
                while (held.TryPeek(out var next, out _) && next.Micros < passed)
                {
                    held.Dequeue();
                    heldBytes -= next.Line.Length + 64;
                    given = next.Micros;
                    yield return new PgFileLine(Lines, Encoding.UTF8.GetString(next.Line));
                }
                if (after is { } last && last.Micros < passed)
                {
                    yield return new PgFileLine(Lines, Encoding.UTF8.GetString(last.Line));
                    yield break;
                }
            }
        }
        finally
        {
            foreach (var (_, events) in heads)
            {
                await events.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Fails when a partition's first event read is not the one after the oldest it keeps now: the hub dropped the events
    /// before it, so those of the stretch may be gone. Event 0 is a partition's first ever.
    /// </summary>
    private async Task CheckNothingDroppedAsync(Dictionary<string, long> firsts, CancellationToken ct)
    {
        if (!firsts.Values.Any(s => s > 0))
        {
            return;
        }
        foreach (var partition in await _hub.PartitionsAsync(ct))
        {
            if (firsts.TryGetValue(partition.Id, out var first) && first > 0 && (partition.IsEmpty || partition.BeginningSequence >= first))
            {
                throw new SourceException($"event hub {_hubName} dropped events of the window to its retention while it was read "
                    + $"(partition {partition.Id}): the window is not read in part");
            }
        }
    }

    /// <summary>
    /// The partition's next event, if the hub took it no later than <paramref name="readTo"/>. A partition numbers its
    /// events one by one: a skipped number is an event the hub dropped while it was read.
    /// </summary>
    private async Task<bool> NextAsync(IAsyncEnumerator<AzureHubEvent> events, long readTo)
    {
        var before = events.Current.Sequence;
        if (!await events.MoveNextAsync())
        {
            return false;
        }
        if (events.Current.Sequence != before + 1)
        {
            throw new SourceException($"event hub {_hubName} skipped events {before + 1} to {events.Current.Sequence - 1} of a partition "
                + "while it was read (dropped to its retention): the window is not read in part");
        }
        return events.Current.EnqueuedMicros <= readTo;
    }

    private static string Utc(long micros) =>
        DateTime.UnixEpoch.AddTicks(micros * 10).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";

    /// <summary>A line held to be put in order, as UTF-8, with where the hub holds its record.</summary>
    private readonly record struct Held(long Micros, long Enqueued, string Partition, long Sequence, int Index, byte[] Line);

    /// <summary>
    /// By the record's time. Records of one millisecond keep the order the hub took them in (an event's records in their
    /// order, events by when the hub took them), and then the partition's, so a window reads the same each time.
    /// </summary>
    private sealed class HeldOrder : IComparer<Held>
    {
        public static readonly HeldOrder Instance = new();

        public int Compare(Held a, Held b) => InOrder(a, b);
    }

    private static int InOrder(Held a, Held b)
    {
        var c = a.Micros.CompareTo(b.Micros);
        if (c == 0)
        {
            c = a.Enqueued.CompareTo(b.Enqueued);
        }
        if (c == 0)
        {
            c = string.CompareOrdinal(a.Partition, b.Partition);
        }
        if (c == 0)
        {
            c = a.Sequence.CompareTo(b.Sequence);
        }
        return c != 0 ? c : a.Index.CompareTo(b.Index);
    }

    /// <summary>The partition's events from <paramref name="fromMicros"/> to its last as it stood, paced, each counted.</summary>
    private async IAsyncEnumerable<AzureHubEvent> EventsAsync(AzureHubPartition partition, long fromMicros,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var e in _hub.EventsAsync(partition.Id, fromMicros, partition.LastSequence, ct))
        {
            Stats.Reads++;
            Stats.Bytes += e.Body.Length;
            Runner.TaskHeartbeat.Beat();
            await PaceAsync(e.Body.Length, ct);
            yield return e;
        }
    }

    /// <summary>
    /// Waits until the bytes read before may have been read at the rate, as the storage reader paces its reads: on the
    /// machine's clock, not the agent's injected one.
    /// </summary>
    private async Task PaceAsync(int bytes, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_nextRead > now)
        {
            await _delay(_nextRead - now, ct);
        }
        _nextRead = (_nextRead > now ? _nextRead : now) + TimeSpan.FromSeconds((double)bytes / _bytesPerSecond);
    }

    /// <summary>
    /// One record of an event: the server's row, another resource's record, or the server's with nothing to read, with
    /// its own time when it has one and its size in the event.
    /// </summary>
    private readonly record struct HubRecord(AzureDiagnosticRecord.Kind Kind, AzureLogRow? Row, long? AtMicros = null, long Bytes = 0);

    /// <summary>
    /// The records of one event, in order. An event that is not <c>{"records": [...]}</c> is one unreadable record of its
    /// own size, whoever sent it.
    /// </summary>
    private List<HubRecord> RecordsOf(AzureHubEvent e)
    {
        var records = new List<HubRecord>();
        try
        {
            using var doc = JsonDocument.Parse(e.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("records", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                records.Add(new HubRecord(AzureDiagnosticRecord.Kind.Unreadable, null, Bytes: e.Body.Length));
                return records;
            }
            foreach (var record in list.EnumerateArray())
            {
                var kind = AzureDiagnosticRecord.Read(record, _resourceId, out var row);
                records.Add(kind == AzureDiagnosticRecord.Kind.Unreadable
                    ? new HubRecord(kind, null, AzureDiagnosticRecord.Micros(record), JsonMarshal.GetRawUtf8Value(record).Length)
                    : new HubRecord(kind, row));
            }
        }
        catch (JsonException)
        {
            records.Add(new HubRecord(AzureDiagnosticRecord.Kind.Unreadable, null, Bytes: e.Body.Length));
        }
        return records;
    }
}
