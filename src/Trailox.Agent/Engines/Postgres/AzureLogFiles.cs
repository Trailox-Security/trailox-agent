using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>One server log file of an Azure Database for PostgreSQL flexible server, as its list gives it.</summary>
/// <param name="Url">Where the file is read: a link that Azure signs for a limited time.</param>
public sealed record AzureLogFile(string Name, long LastModifiedMicros, long SizeBytes, string Url)
{
    /// <summary>The hour in the name (<c>postgresql_2026_01_15_10_00_00.log</c>); null for a name with none.</summary>
    public long? StartMicros => PgLogFileNames.StartMicros(Name);
}

/// <summary>The two reads the agent makes for <c>log_source: azure_files</c>. A seam, so tests run without Azure.</summary>
public interface IAzureLogFiles
{
    /// <summary>The server's log files.</summary>
    Task<IReadOnlyList<AzureLogFile>> ListAsync(CancellationToken ct);

    /// <summary>Up to <paramref name="count"/> bytes of the file from <paramref name="offset"/>: fewer at its end, none past it.</summary>
    Task<byte[]> ReadAsync(AzureLogFile file, long offset, int count, CancellationToken ct);
}

/// <summary>A file's link no longer reads (it expired, or the file is gone): the files are listed again.</summary>
public sealed class AzureLogFileLinkException : SourceException
{
    public AzureLogFileLinkException(string message) : base(message)
    {
    }
}

/// <summary>
/// The Azure Resource Manager calls of the agent in one subscription, shared by every source it reads there: a list of
/// log files is one read of the subscription's.
/// </summary>
/// <remarks>
/// Azure meters a subscription's reads per identity: a burst, then a steady rate, shared with whatever else the identity
/// reads. One list per window is far below it; the budget keeps several sources, or a long catch-up, from taking it.
/// </remarks>
public sealed class AzureCallBudget
{
    public const double DefaultCallsPerSecond = 2;

    private static readonly ConcurrentDictionary<string, AzureCallBudget> BySubscription = new(StringComparer.OrdinalIgnoreCase);

    private readonly RdsCallBudget _slots;

    public AzureCallBudget(double callsPerSecond) => _slots = new RdsCallBudget(callsPerSecond);

    public static AzureCallBudget For(string subscription) => BySubscription.GetOrAdd(subscription, _ => new AzureCallBudget(DefaultCallsPerSecond));

    /// <summary>Waits for the next free slot.</summary>
    public Task WaitAsync(CancellationToken ct)
    {
        var wait = _slots.Reserve(DateTime.UtcNow);
        return wait > TimeSpan.Zero ? Task.Delay(wait, ct) : Task.CompletedTask;
    }
}

/// <summary>
/// The server's log files through Azure Resource Manager (<c>Microsoft.DBforPostgreSQL/flexibleServers/logFiles</c>),
/// as the agent's own Azure identity, and each file read in ranges from the link the list gives.
/// </summary>
/// <remarks>
/// The identity: the agent's managed identity first (workload identity on AKS, then the VM's or the container's own),
/// then a service principal from <c>AZURE_TENANT_ID</c>, <c>AZURE_CLIENT_ID</c> and <c>AZURE_CLIENT_SECRET</c> (or
/// <c>AZURE_CLIENT_CERTIFICATE_PATH</c>). It needs <c>Microsoft.DBforPostgreSQL/flexibleServers/logFiles/read</c> on
/// the server, and nothing else: the links are signed, so reading a file takes no role.
/// </remarks>
public sealed class ArmAzureLogFiles : IAzureLogFiles
{
    public const string ApiVersion = "2024-08-01";

    private static readonly TokenRequestContext Arm = new(new[] { "https://management.azure.com/.default" });

    private readonly HttpClient _http;
    private readonly TokenCredential _credential;
    private readonly AzureCallBudget _budget;
    private readonly string _server;
    private readonly string _list;
    private AccessToken _token;

    public ArmAzureLogFiles(HttpClient http, string subscription, string resourceGroup, string server, TokenCredential? credential = null)
    {
        _http = http;
        _credential = credential ?? Credential();
        _budget = AzureCallBudget.For(subscription);
        _server = server;
        _list = $"https://management.azure.com/subscriptions/{Uri.EscapeDataString(subscription)}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}"
            + $"/providers/Microsoft.DBforPostgreSQL/flexibleServers/{Uri.EscapeDataString(server)}/logFiles?api-version={ApiVersion}";
    }

    /// <summary>The managed identity first, then a service principal from the environment; no developer sign-in.</summary>
    internal static TokenCredential Credential() => new ChainedTokenCredential(
        new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            // Only workload identity and the managed identity: DefaultAzureCredential probes the managed identity
            // endpoint briefly, so a host with none goes on to the service principal at once.
            ExcludeEnvironmentCredential = true,
            ExcludeAzureCliCredential = true,
            ExcludeAzureDeveloperCliCredential = true,
            ExcludeAzurePowerShellCredential = true,
            ExcludeVisualStudioCredential = true,
            ExcludeVisualStudioCodeCredential = true,
            ExcludeInteractiveBrowserCredential = true,
            ExcludeBrokerCredential = true,
        }),
        new EnvironmentCredential());

    public async Task<IReadOnlyList<AzureLogFile>> ListAsync(CancellationToken ct)
    {
        var files = new List<AzureLogFile>();
        string? next = _list;
        while (next != null)
        {
            await _budget.WaitAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
            using var response = await SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw Worded(response.StatusCode, body);
            }
            using var doc = JsonDocument.Parse(body);
            foreach (var f in doc.RootElement.TryGetProperty("value", out var value) ? value.EnumerateArray() : default)
            {
                if (Parse(f) is { } file)
                {
                    files.Add(file);
                }
            }
            next = doc.RootElement.TryGetProperty("nextLink", out var link) && link.ValueKind == JsonValueKind.String ? link.GetString() : null;
            // A next page is Resource Manager's own, never a host the answer could name.
            if (next != null && !next.StartsWith("https://management.azure.com/", StringComparison.OrdinalIgnoreCase))
            {
                throw new SourceException($"list the log files of {_server}: the next page is not on management.azure.com");
            }
        }
        return files;
    }

    /// <summary>One entry of the list: name, last write, size and link; null for one without a link.</summary>
    internal static AzureLogFile? Parse(JsonElement f)
    {
        var props = f.TryGetProperty("properties", out var p) ? p : default;
        string? Str(JsonElement o, string key) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var name = Str(f, "name");
        var url = Str(props, "url");
        if (name == null || url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }
        var modified = DateTimeOffset.TryParse(Str(props, "lastModifiedTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m)
            ? (m.UtcDateTime - DateTime.UnixEpoch).Ticks / 10
            : 0;
        var kb = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("sizeInKb", out var size) && size.TryGetInt64(out var s) ? s : 0;
        return new AzureLogFile(name, modified, kb * AzureLogReader.SizeUnit, url);
    }

    public async Task<byte[]> ReadAsync(AzureLogFile file, long offset, int count, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
        using var response = await SendAsync(request, ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.PartialContent:
                return await response.Content.ReadAsByteArrayAsync(ct);
            case HttpStatusCode.OK:
                // A server that ignored the range sent the whole file.
                var all = await response.Content.ReadAsByteArrayAsync(ct);
                return offset >= all.Length ? Array.Empty<byte>() : all.AsSpan((int)offset, (int)Math.Min(count, all.Length - offset)).ToArray();
            case HttpStatusCode.RequestedRangeNotSatisfiable:
                return Array.Empty<byte>();
            case HttpStatusCode.Forbidden or HttpStatusCode.NotFound:
                throw new AzureLogFileLinkException($"read {file.Name} of {_server}: its link answered {(int)response.StatusCode}");
            default:
                throw new SourceException($"read {file.Name} of {_server} failed: {(int)response.StatusCode} {response.ReasonPhrase}");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceException($"Azure {request.RequestUri?.Host}: {ex.Message}");
        }
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
        {
            return _token.Token;
        }
        try
        {
            _token = await _credential.GetTokenAsync(Arm, ct);
            return _token.Token;
        }
        catch (AuthenticationFailedException ex)
        {
            throw new SourceException($"list the log files of {_server}: no Azure identity ({Runner.EndpointSession.Trim(ex.Message)}). Give the agent "
                + "a managed identity, or a service principal in AZURE_TENANT_ID, AZURE_CLIENT_ID and AZURE_CLIENT_SECRET");
        }
    }

    /// <summary>A failed list as what to change.</summary>
    private SourceException Worded(HttpStatusCode status, string body)
    {
        var code = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            code = doc.RootElement.TryGetProperty("error", out var e) && e.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
        }
        return status switch
        {
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => new SourceException(
                $"list the log files of {_server}: access denied ({code}). The agent's Azure identity needs "
                + "Microsoft.DBforPostgreSQL/flexibleServers/logFiles/read on the server"),
            HttpStatusCode.NotFound => new SourceException(
                $"list the log files of {_server}: no such server ({code}): check options.azure_subscription, azure_resource_group and azure_server"),
            _ => new SourceException($"list the log files of {_server} failed: {(int)status} {code}".TrimEnd()),
        };
    }
}

/// <summary>What one read of the Azure files did.</summary>
public sealed class AzureReadStats
{
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<(string File, long Offset), (long? At, long Bytes)> _overlong = new();

    /// <summary>The files read, each once however often a look-back went back to it.</summary>
    public int Files => _files.Count;

    internal void Read(string file) => _files.Add(file);

    /// <summary>Everything downloaded, the look-backs' and the binary searches' reads included.</summary>
    public long Bytes { get; internal set; }
    public int Reads { get; internal set; }

    /// <summary>Rows the source could not make a line of (a Log Analytics row with no message); counted as unreadable.</summary>
    public int Unreadable { get; internal set; }

    /// <summary>A line passed over as longer than the longest kept: where it starts in its file, its time, and its size.</summary>
    internal void Overlong(string file, long offset, long? atMicros, long bytes) => _overlong.TryAdd((file, offset), (atMicros, bytes));

    /// <summary>
    /// The lines passed over as longer than <see cref="AzureLogReader.MaxLineBytes"/> whose time is in the window, or
    /// that have none, and their size: each once, however often a look-back read it again. They count as unreadable
    /// in the window of their time, as the parser counts a line it cannot read, and in its <c>log_bytes</c>.
    /// </summary>
    public (int Lines, long Bytes) OverlongIn(long fromMicros, long toMicros)
    {
        var lines = _overlong.Values.Where(l => l.At is not { } t || (t >= fromMicros && t < toMicros)).ToList();
        return (lines.Count, lines.Sum(l => l.Bytes));
    }
}

/// <summary>
/// Reads the lines of an Azure server's log for a stretch of time, through <see cref="IAzureLogFiles"/>. Azure writes
/// one file an hour and keeps it 1 to 7 days, so a window reads its part of a file only: the offset where the window
/// begins is found by halving the file on the times of its lines, then the file is read from there in ranges.
/// </summary>
public sealed class AzureLogReader : IAzureLog
{
    public const int ChunkBytes = 4 << 20;
    public const int ProbeBytes = 64 << 10;

    /// <summary>
    /// The longest line read. Azure's download writes a record on one line, its statement too, however long; a longer
    /// line is passed over to its newline, never held whole, and counted unreadable (<see cref="AzureReadStats.OverlongIn"/>).
    /// </summary>
    public const int MaxLineBytes = 16 << 20;

    /// <summary>
    /// What is kept of a line passed over: its start, as much as the prefix is looked for in (<see cref="PgLineFormat.HeadChars"/>
    /// characters, each at most 4 bytes), so its time.
    /// </summary>
    private const int HeadBytes = 4 * PgLineFormat.HeadChars;

    /// <summary>
    /// What one of the list's <c>sizeInKb</c> is: a thousand bytes, rounded down (a file of 103,233 bytes is listed as
    /// 103), so the size listed is a lower bound.
    /// </summary>
    public const int SizeUnit = 1000;

    private const long HourMicros = 3_600_000_000L;

    private readonly IAzureLogFiles _api;
    private readonly TimeSpan _interval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _probeBytes;
    private readonly int _chunkBytes;
    private readonly int _maxLineBytes;
    private IReadOnlyList<AzureLogFile>? _files;
    private DateTime _nextRead = DateTime.MinValue;

    /// <param name="readsPerSecond">How fast the files are read, at most.</param>
    /// <param name="chunkBytes">The size of a range read; smaller in tests.</param>
    /// <param name="maxLineBytes">The longest line read (<see cref="MaxLineBytes"/>); smaller in tests.</param>
    public AzureLogReader(IAzureLogFiles api, double readsPerSecond, Func<TimeSpan, CancellationToken, Task>? delay = null,
        int probeBytes = ProbeBytes, int chunkBytes = ChunkBytes, int maxLineBytes = MaxLineBytes)
    {
        _api = api;
        _interval = TimeSpan.FromSeconds(1 / Math.Max(0.1, readsPerSecond));
        _delay = delay ?? Task.Delay;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);
        _probeBytes = probeBytes;
        _chunkBytes = chunkBytes;
        _maxLineBytes = maxLineBytes;
    }

    public AzureReadStats Stats { get; } = new();

    /// <summary>The hour of the oldest file: Azure keeps the files for <c>logfiles.retention_days</c>.</summary>
    public async Task<long?> OldestMicrosAsync(CancellationToken ct) =>
        (await FilesAsync(ct)).Select(f => f.StartMicros).Where(s => s != null).Min();

    /// <summary>The files, oldest first; listed once per reader, and again when a link no longer reads.</summary>
    public async Task<IReadOnlyList<AzureLogFile>> FilesAsync(CancellationToken ct, bool again = false)
    {
        if (_files == null || again)
        {
            _files = (await _api.ListAsync(ct))
                .Where(f => f.Name.EndsWith(".log", StringComparison.Ordinal))
                .OrderBy(f => f.StartMicros ?? long.MinValue).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
        }
        return _files;
    }

    /// <summary>
    /// Whether the log already holds what was written up to <paramref name="micros"/>: the newest file's last line is past
    /// it. Azure writes the files about every 20 minutes, each time the current hour's and the hour before's, so a
    /// newer file alone does not say the hour before is whole: its last lines can come with the next write.
    /// </summary>
    public async Task<bool> WrittenPastAsync(long micros, Func<string, long?> timeOf, CancellationToken ct)
    {
        var files = await FilesAsync(ct);
        if (files.LastOrDefault() is not { } newest)
        {
            return false;
        }
        var offset = Math.Max(0, newest.SizeBytes - _probeBytes);
        var tail = await ReadAsync(newest, offset, _probeBytes + 2 * SizeUnit, ct);
        return LastTime(tail, timeOf, wholeFirstLine: offset == 0) is { } last && last >= micros;
    }

    public async IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var margin = PgWindowReader.StopMarginMicros;
        var files = await FilesAsync(ct);
        // A file holds its own hour's lines, in order (measured over six hours of files): one whose hour ended before
        // the stretch has none of it, though Azure writes it again for some time after.
        foreach (var file in files.Where(f => (f.StartMicros ?? long.MinValue) <= toMicros + margin && f.LastModifiedMicros >= fromMicros - margin
                     && !(f.StartMicros is { } start && start + HourMicros <= fromMicros - margin)))
        {
            Stats.Read(file.Name);
            var offset = (file.StartMicros ?? long.MinValue) < fromMicros ? await OffsetOfAsync(file, fromMicros - margin, timeOf, ct) : 0;
            long? last = null;
            await foreach (var line in LinesFromAsync(file, offset, ct))
            {
                var at = timeOf(line.Text);
                if (line.Overlong)
                {
                    // Only its start was kept. It counts in the window of its own time, else of the line before it,
                    // else (no line before it read) of the file's hour: never in every window that reads it.
                    Stats.Overlong(file.Name, line.Offset, at ?? last ?? file.StartMicros, line.Bytes + 1);
                }
                else
                {
                    yield return new PgFileLine(file.Name, line.Text);
                }
                if (at is { } t)
                {
                    last = t;
                    if (t > toMicros + margin)
                    {
                        yield break;
                    }
                }
            }
        }
    }

    /// <summary>A byte offset at or before the file's first line of <paramref name="targetMicros"/>, as <see cref="PgLogDirectory.OffsetOf"/>.</summary>
    private async Task<long> OffsetOfAsync(AzureLogFile file, long targetMicros, Func<string, long?> timeOf, CancellationToken ct)
    {
        // The list gives the size in whole thousands of bytes, rounded down, and the file grows while it is read.
        long lo = 0, hi = file.SizeBytes + SizeUnit;
        while (hi - lo > _probeBytes)
        {
            var mid = lo + (hi - lo) / 2;
            var probe = await ReadAsync(file, mid, _probeBytes, ct);
            if (PgLogDirectory.FirstTime(probe, timeOf) is { } at && at < targetMicros)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    /// <summary>
    /// A line of a file, or (<paramref name="Overlong"/>) the start of one passed over: <paramref name="Offset"/> is
    /// where it starts, and <paramref name="Bytes"/> its size, without its newline.
    /// </summary>
    private readonly record struct FileLine(string Text, long Offset, long Bytes, bool Overlong);

    /// <summary>
    /// The file's lines from <paramref name="offset"/>, in ranges; past 0, the first (partial) line is left out. A line
    /// longer than a range is carried across ranges in one growing buffer, and only each new range is searched for its
    /// newline, so a long line costs its length, not its length times its ranges. One past the longest kept is passed
    /// over to its newline as it comes: only its start is given, as <see cref="FileLine.Overlong"/>.
    /// </summary>
    private async IAsyncEnumerable<FileLine> LinesFromAsync(AzureLogFile file, long offset, [EnumeratorCancellation] CancellationToken ct)
    {
        var carried = new ArrayBufferWriter<byte>();
        string? passed = null;   // the start of a line past the longest kept, while the rest of it is passed over
        var lineStart = offset;
        var skip = offset > 0;
        while (true)
        {
            var chunk = await ReadAsync(file, offset, _chunkBytes, ct);
            var chunkStart = offset;
            offset += chunk.Length;
            var start = 0;
            for (var nl = Array.IndexOf(chunk, (byte)'\n'); nl >= 0; nl = Array.IndexOf(chunk, (byte)'\n', start))
            {
                if (!skip)
                {
                    yield return Ended(carried, passed, chunk.AsMemory(start, nl - start), lineStart, chunkStart + nl);
                }
                skip = false;
                passed = null;
                carried.ResetWrittenCount();
                start = nl + 1;
                lineStart = chunkStart + start;
            }
            var rest = chunk.AsMemory(start);
            if (skip || passed != null || rest.IsEmpty)
            {
                // The partial first line, or a line past the longest kept: nothing more of it is kept.
            }
            else if (carried.WrittenCount + rest.Length > _maxLineBytes)
            {
                passed = Head(carried, rest);
                carried.ResetWrittenCount();
            }
            else
            {
                carried.Write(rest.Span);
            }
            if (chunk.Length < _chunkBytes)
            {
                // The end of the file: Azure writes whole lines, so what is left is the last one.
                if (!skip && (passed != null || carried.WrittenCount > 0))
                {
                    yield return Ended(carried, passed, ReadOnlyMemory<byte>.Empty, lineStart, offset);
                }
                yield break;
            }
        }
    }

    /// <summary>
    /// The line from <paramref name="lineStart"/> to <paramref name="end"/> that is what was carried and then
    /// <paramref name="tail"/>: whole, or only its start when it is past the longest kept (already, as
    /// <paramref name="passed"/>, or with <paramref name="tail"/>).
    /// </summary>
    private FileLine Ended(ArrayBufferWriter<byte> carried, string? passed, ReadOnlyMemory<byte> tail, long lineStart, long end) =>
        passed != null || carried.WrittenCount + tail.Length > _maxLineBytes
            ? new FileLine(passed ?? Head(carried, tail), lineStart, end - lineStart, Overlong: true)
            : new FileLine(Whole(carried, tail), lineStart, end - lineStart, Overlong: false);

    /// <summary>The line that is what was carried and then <paramref name="tail"/>.</summary>
    private static string Whole(ArrayBufferWriter<byte> carried, ReadOnlyMemory<byte> tail)
    {
        if (carried.WrittenCount == 0)
        {
            return Encoding.UTF8.GetString(tail.Span);
        }
        if (!tail.IsEmpty)
        {
            // Not an empty write: on a full buffer it would double it.
            carried.Write(tail.Span);
        }
        return Encoding.UTF8.GetString(carried.WrittenSpan);
    }

    /// <summary>The start, up to <see cref="HeadBytes"/>, of the line that is what was carried and then <paramref name="next"/>.</summary>
    private static string Head(ArrayBufferWriter<byte> carried, ReadOnlyMemory<byte> next)
    {
        var head = new byte[Math.Min(HeadBytes, carried.WrittenCount + next.Length)];
        var fromCarried = Math.Min(head.Length, carried.WrittenCount);
        carried.WrittenSpan[..fromCarried].CopyTo(head);
        next.Span[..(head.Length - fromCarried)].CopyTo(head.AsSpan(fromCarried));
        return Encoding.UTF8.GetString(head);
    }

    private async Task<byte[]> ReadAsync(AzureLogFile file, long offset, int count, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_nextRead > now)
        {
            await _delay(_nextRead - now, ct);
        }
        _nextRead = (_nextRead > now ? _nextRead : now) + _interval;
        Stats.Reads++;
        // The newest link for the file: a list made since its caller had it may have given a new one.
        file = _files?.FirstOrDefault(f => f.Name == file.Name) ?? file;
        byte[] bytes;
        try
        {
            bytes = await _api.ReadAsync(file, offset, count, ct);
        }
        catch (AzureLogFileLinkException)
        {
            // The link expired: a new list gives a new one. A file that is no longer listed has none to read.
            if ((await FilesAsync(ct, again: true)).FirstOrDefault(f => f.Name == file.Name) is not { } fresh)
            {
                return Array.Empty<byte>();
            }
            bytes = await _api.ReadAsync(fresh, offset, count, ct);
        }
        Stats.Bytes += bytes.Length;
        Runner.TaskHeartbeat.Beat();
        return bytes;
    }

    /// <param name="wholeFirstLine">The bytes start at the file's start, so the first line is whole, not the tail of one.</param>
    private static long? LastTime(byte[] bytes, Func<string, long?> timeOf, bool wholeFirstLine)
    {
        var lines = Encoding.UTF8.GetString(bytes).Split('\n');
        for (var i = lines.Length - 1; i >= (wholeFirstLine ? 0 : 1); i--)
        {
            if (timeOf(lines[i]) is { } at)
            {
                return at;
            }
        }
        return null;
    }
}
