using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Azure.Core;
using Azure.Identity;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>One hourly blob of a server's <c>PostgreSQLLogs</c> in a storage account, as a list gives it.</summary>
public sealed record AzureLogBlob(string Name, long LastModifiedMicros, long SizeBytes)
{
    /// <summary>The hour in the name; null for a name that is not a diagnostic setting's hourly blob.</summary>
    public long? HourMicros => AzureStorageNames.HourMicros(Name);
}

/// <summary>The reads the agent makes for <c>log_source: azure_storage</c>. A seam, so tests run without Azure.</summary>
public interface IAzureLogBlobs
{
    /// <summary>Up to <paramref name="max"/> blobs whose names begin with <paramref name="prefix"/>, in order of name.</summary>
    Task<IReadOnlyList<AzureLogBlob>> ListAsync(string prefix, int max, CancellationToken ct);

    /// <summary>Up to <paramref name="count"/> bytes of the blob from <paramref name="offset"/>: fewer at its end, none past it or for a blob gone.</summary>
    Task<byte[]> ReadAsync(string name, long offset, int count, CancellationToken ct);
}

/// <summary>
/// Where a diagnostic setting writes a server's <c>PostgreSQLLogs</c> in a storage account: container
/// <c>insights-logs-postgresqllogs</c>, one append blob an hour,
/// <c>resourceId=/SUBSCRIPTIONS/.../FLEXIBLESERVERS/{SERVER}/y=2026/m=01/d=15/h=15/m=00/PT1H.json</c>.
/// </summary>
/// <remarks>
/// Measured: a blob holds one JSON record a line, each the server's record that Log Analytics holds as a row, filed in the
/// blob of its own hour by its own time. Records come in appends about once a minute, each holding about the minute
/// before, so a line reaches its blob about 1 to 2½ minutes after it is written. The names sort as their hours do.
/// </remarks>
public static class AzureStorageNames
{
    public const string DefaultContainer = "insights-logs-postgresqllogs";

    /// <summary>
    /// An hour's name. ⚠ [0-9], never \d: .NET's \d also matches other scripts' digits, which int.Parse refuses, and a
    ///   blob named so by anyone who can write to the container would fail every read of the server.
    /// </summary>
    private static readonly Regex Hourly = new(@"/y=([0-9]{4})/m=([0-9]{2})/d=([0-9]{2})/h=([0-9]{2})/m=00/PT1H\.json\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The names of a server's blobs begin with this, then <c>/y=</c>. A replica's begin with its own name.</summary>
    public static string ServerPrefix(string resourceId) => "resourceId=" + resourceId.ToUpperInvariant();

    public static string HourName(string serverPrefix, long micros) =>
        serverPrefix + "/" + Utc(micros).ToString("'y='yyyy'/m='MM'/d='dd'/h='HH'/m=00/PT1H.json'", CultureInfo.InvariantCulture);

    public static string DayPrefix(string serverPrefix, long micros) =>
        serverPrefix + "/" + Utc(micros).ToString("'y='yyyy'/m='MM'/d='dd'/'", CultureInfo.InvariantCulture);

    public static string MonthPrefix(string serverPrefix, long micros) =>
        serverPrefix + "/" + Utc(micros).ToString("'y='yyyy'/m='MM'/'", CultureInfo.InvariantCulture);

    public static long? HourMicros(string name)
    {
        var m = Hourly.Match(name);
        if (!m.Success)
        {
            return null;
        }
        int N(int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        try
        {
            return (new DateTime(N(1), N(2), N(3), N(4), 0, 0, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal static DateTime Utc(long micros) => DateTime.UnixEpoch.AddTicks(micros * 10);
}

/// <summary>
/// A storage account's blob service, read as the agent's own Azure identity (<see cref="ArmAzureLogFiles.Credential"/>):
/// one container listed and its blobs read in ranges.
/// </summary>
/// <remarks>
/// It needs Storage Blob Data Reader on the container (or the account), and nothing else: a reader cannot write, delete
/// or lease a blob, so it cannot take records from another reader. The account's network rules must let the agent in.
/// </remarks>
public sealed class ArmAzureStorageLogs : IAzureLogBlobs
{
    public const string ApiVersion = "2023-11-03";

    /// <summary>The most names one list answers.</summary>
    public const int MaxResults = 5000;

    /// <summary>How often a busy or failed request (429, 500, 503) is sent again before the read fails.</summary>
    internal const int Retries = 3;

    private static readonly TokenRequestContext Scope = new(new[] { "https://storage.azure.com/.default" });

    private static readonly XmlReaderSettings Xml = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    private readonly HttpClient _http;
    private readonly TokenCredential _credential;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string _account;
    private readonly string _container;
    private readonly string _server;
    private readonly string _base;
    private AccessToken _token;

    public ArmAzureStorageLogs(HttpClient http, string account, string container, string server, TokenCredential? credential = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _credential = credential ?? ArmAzureLogFiles.Credential();
        _delay = delay ?? Task.Delay;
        _account = account;
        _container = container;
        _server = server;
        _base = $"https://{Uri.EscapeDataString(account)}.blob.core.windows.net/{Uri.EscapeDataString(container)}";
    }

    private string What => $"read {_server}'s log in storage account {_account}";

    public async Task<IReadOnlyList<AzureLogBlob>> ListAsync(string prefix, int max, CancellationToken ct)
    {
        var blobs = new List<AzureLogBlob>();
        string? marker = null;
        do
        {
            var url = $"{_base}?restype=container&comp=list&prefix={Uri.EscapeDataString(prefix)}"
                + $"&maxresults={Math.Min(MaxResults, max - blobs.Count)}" + (marker != null ? "&marker=" + Uri.EscapeDataString(marker) : "");
            using var response = await SendAsync(url, null, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw await WordedAsync(response, ct);
            }
            XDocument doc;
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                using var reader = XmlReader.Create(body, Xml);
                doc = XDocument.Load(reader);
            }
            catch (XmlException)
            {
                throw new SourceException($"{What}: the list is not XML");
            }
            foreach (var blob in doc.Root?.Element("Blobs")?.Elements("Blob") ?? Enumerable.Empty<XElement>())
            {
                if (Parse(blob) is { } parsed)
                {
                    blobs.Add(parsed);
                }
            }
            marker = doc.Root?.Element("NextMarker")?.Value is { Length: > 0 } next ? next : null;
        }
        while (marker != null && blobs.Count < max);
        return blobs.Count > max ? blobs.Take(max).ToList() : blobs;
    }

    /// <summary>One entry of the list: name, last write and size; null for one without a name.</summary>
    private static AzureLogBlob? Parse(XElement blob)
    {
        var name = blob.Element("Name")?.Value;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        var props = blob.Element("Properties");
        var modified = DateTimeOffset.TryParseExact(props?.Element("Last-Modified")?.Value, "r", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var m) ? (m.UtcDateTime - DateTime.UnixEpoch).Ticks / 10 : 0;
        var size = long.TryParse(props?.Element("Content-Length")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;
        return new AzureLogBlob(name, modified, size);
    }

    public async Task<byte[]> ReadAsync(string name, long offset, int count, CancellationToken ct)
    {
        if (count <= 0)
        {
            return Array.Empty<byte>();
        }
        // Each part of the name escaped, its '/' kept: the name is the blob's path in the container.
        var url = _base + "/" + string.Join("/", name.Split('/').Select(Uri.EscapeDataString));
        using var response = await SendAsync(url, $"bytes={offset}-{offset + count - 1}", ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.PartialContent:
                return await response.Content.ReadAsByteArrayAsync(ct);
            case HttpStatusCode.OK:
                // A service that ignored the range sent the whole blob.
                var all = await response.Content.ReadAsByteArrayAsync(ct);
                return offset >= all.Length ? Array.Empty<byte>() : all.AsSpan((int)offset, (int)Math.Min(count, all.Length - offset)).ToArray();
            case HttpStatusCode.RequestedRangeNotSatisfiable:
                return Array.Empty<byte>();
            case HttpStatusCode.NotFound when Code(response) == "BlobNotFound":
                // Deleted since it was listed (a lifecycle rule): it holds nothing to read.
                return Array.Empty<byte>();
            default:
                throw await WordedAsync(response, ct);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string url, string? range, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
            request.Headers.TryAddWithoutValidation("x-ms-version", ApiVersion);
            request.Headers.TryAddWithoutValidation("x-ms-date", DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture));
            if (range != null)
            {
                request.Headers.TryAddWithoutValidation("x-ms-range", range);
            }
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new SourceException($"Azure {request.RequestUri?.Host}: {ex.Message}");
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError
                && attempt < Retries)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 << attempt);
                response.Dispose();
                await _delay(wait, ct);
                continue;
            }
            return response;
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
            _token = await _credential.GetTokenAsync(Scope, ct);
            return _token.Token;
        }
        catch (AuthenticationFailedException ex)
        {
            throw new SourceException($"{What}: no Azure identity ({Runner.EndpointSession.Trim(ex.Message)}). Give the agent a managed "
                + "identity, or a service principal in AZURE_TENANT_ID, AZURE_CLIENT_ID and AZURE_CLIENT_SECRET");
        }
    }

    /// <summary>The blob service's error code: its header, which every error answer carries.</summary>
    private static string Code(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-ms-error-code", out var codes) ? codes.FirstOrDefault() ?? "" : "";

    /// <summary>A refused request as what to change.</summary>
    private async Task<SourceException> WordedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var code = Code(response);
        if (code.Length == 0)
        {
            // An answer without the header: the code is in its body, <Error><Code>.
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                using var reader = XmlReader.Create(body, Xml);
                code = XDocument.Load(reader).Root?.Element("Code")?.Value ?? "";
            }
            catch (XmlException)
            {
            }
        }
        code = Runner.EndpointSession.Trim(code);
        return response.StatusCode switch
        {
            HttpStatusCode.Forbidden when code == "AuthorizationFailure" => new SourceException(
                $"{What}: the account refused the agent ({code}): most often its network rules do not let the agent's network in "
                + "(the account's Networking: the agent's address or virtual network, or a private endpoint)"),
            HttpStatusCode.Forbidden => new SourceException(
                $"{What}: access denied ({code}). The agent's Azure identity needs Storage Blob Data Reader on container {_container} "
                + "(or on the account); nothing more"),
            HttpStatusCode.Unauthorized => new SourceException($"{What}: Azure did not accept the agent's token ({code})"),
            HttpStatusCode.NotFound when code == "ContainerNotFound" => new SourceException(
                $"{What}: no container {_container} in storage account {_account}. A diagnostic setting makes it with the first record "
                + "it sends: check the server's diagnostic setting, options.azure_storage_account and azure_storage_container"),
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => new SourceException($"{What}: busy ({code}), {Retries + 1} times"),
            _ => new SourceException($"{What} failed: {(int)response.StatusCode} {code}".TrimEnd()),
        };
    }
}

/// <summary>
/// Reads the lines of an Azure server's log for a stretch of time from the hourly blobs a diagnostic setting writes to a
/// storage account (<see cref="IAzureLogBlobs"/>): each record made the line the server log download would hold
/// (<see cref="AzureDiagnosticRecord"/>), so every step after the line is the same as for the other Azure sources.
/// </summary>
/// <remarks>
/// A blob holds its hour's records in the order they were written, and grows by an append about once a minute. A window
/// reads its part of a blob only: the offset where it begins is found by halving the blob on the times of its records,
/// as for the download. 🔴 The lines written just before a server stops reach the blob only when it starts again, after
/// the lines before them, in the blob of their own hour (measured: 20 hours late). They are still in order there.
/// <para>
/// 🔴 A RECORD THAT CANNOT BE MADE A LINE COUNTS ONCE, in the window of its time, as the parser counts a line it cannot
///    read: the window before reads 5 s past its end, the window after begins a little before its start, and a
///    look-back reads earlier records again, all with the same reader's stats. It is kept by its place in the blob
///    (<see cref="AzureReadStats.PassedOver"/>). Its time is its own <c>time</c>, from its start when it is too long
///    to read whole; else the time of the record before it in the blob; else the blob's hour. Every read that reaches it
///    through the record before it gives it that time. One that reaches it without that record began inside the blob,
///    where halving it landed: just before a record older than the read's window less 5 s, so the record it missed is
///    older too, as is the blob's hour, and that read's window does not count it.
/// </para>
/// </remarks>
public sealed class AzureStorageLogReader : IAzureLog
{
    public const int ChunkBytes = 4 << 20;
    public const int ProbeBytes = 64 << 10;

    /// <summary>
    /// The longest record read: a longer one is passed over to its newline, never held whole (a blob is anyone's who can
    /// write to the container), and counted unreadable unless its start names another server or category. Log Analytics
    /// leaves out a record past about 64 KB, so this keeps far more than the other Azure source does.
    /// </summary>
    public const int MaxRecordBytes = 16 << 20;

    /// <summary>What is kept of a record passed over: its start, where Azure writes its <c>time</c>, <c>resourceId</c> and <c>category</c>.</summary>
    private const int HeadBytes = 4 << 10;

    /// <summary>The most names one list returns: a month of hourly blobs is 744.</summary>
    private const int ListMax = 10_000;

    private const long HourMicros = 3_600_000_000L;
    private const long DayMicros = 24 * HourMicros;

    /// <summary>What the lines are filed under: one name for all, as Log Analytics' rows, since no record spans two blobs.</summary>
    private const string Lines = AzureDiagnosticRecord.Category;

    private readonly IAzureLogBlobs _blobs;
    private readonly string _resourceId;
    private readonly string _prefix;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _interval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _probeBytes;
    private readonly int _chunkBytes;
    private readonly int _maxRecordBytes;
    private DateTime _nextRead = DateTime.MinValue;

    /// <param name="resourceId">The server's resource id: only its records are read (<see cref="AzureDiagnosticRecord.ResourceId"/>).</param>
    /// <param name="readsPerSecond">How fast the blobs are read, at most.</param>
    public AzureStorageLogReader(IAzureLogBlobs blobs, string resourceId, double readsPerSecond, Func<DateTime>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, int probeBytes = ProbeBytes, int chunkBytes = ChunkBytes,
        int maxRecordBytes = MaxRecordBytes)
    {
        _blobs = blobs;
        _resourceId = resourceId;
        _prefix = AzureStorageNames.ServerPrefix(resourceId);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _interval = TimeSpan.FromSeconds(1 / Math.Max(0.1, readsPerSecond));
        _delay = delay ?? Task.Delay;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(probeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecordBytes);
        _probeBytes = probeBytes;
        _chunkBytes = chunkBytes;
        _maxRecordBytes = maxRecordBytes;
    }

    public AzureReadStats Stats { get; } = new();

    /// <summary>
    /// The time of the server's first record kept, from its first blob: the account keeps them for its lifecycle rules,
    /// or for good. Its hour when the blob's start holds no record of the server.
    /// </summary>
    public async Task<long?> OldestMicrosAsync(CancellationToken ct)
    {
        if ((await _blobs.ListAsync(_prefix + "/y=", 1, ct)).FirstOrDefault() is not { HourMicros: { } hour } blob)
        {
            return null;
        }
        if (blob.SizeBytes > 0)
        {
            var start = await ReadAsync(blob.Name, 0, (int)Math.Min(_probeBytes, blob.SizeBytes), ct);
            foreach (var (from, length) in WholeLines(start, skipFirst: false, lastToo: start.Length == blob.SizeBytes))
            {
                if (AzureDiagnosticRecord.Read(start.AsMemory(from, length), _resourceId, out var row) == AzureDiagnosticRecord.Kind.Row)
                {
                    return row!.Micros;
                }
            }
        }
        return hour;
    }

    /// <summary>The server's blobs whose hour ends in the last day, oldest first.</summary>
    public async Task<IReadOnlyList<AzureLogBlob>> LastDayAsync(CancellationToken ct)
    {
        var now = Micros(_utcNow());
        var from = now - DayMicros;
        var blobs = await ListDaysAsync(from, now, ct);
        return blobs.Where(b => b.HourMicros is { } h && h + HourMicros > from && h <= now).ToList();
    }

    /// <summary>
    /// The time of the server's first record at or after <paramref name="micros"/>, in whichever blob it is; null when the
    /// account holds none. The blob of that hour is searched from where the time begins, then each later blob from its
    /// start. The day of the hour is listed first, then the day after; past that, a month at a time up to now (a server
    /// stopped for days writes nothing).
    /// </summary>
    public async Task<long?> FirstRecordAtOrAfterAsync(long micros, CancellationToken ct)
    {
        var hour = micros / HourMicros * HourMicros;
        var now = Micros(_utcNow());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prefix in PrefixesFrom(hour, now))
        {
            var blobs = (await _blobs.ListAsync(prefix, ListMax, ct))
                .Where(b => b.HourMicros >= hour && b.SizeBytes > 0 && seen.Add(b.Name))
                .OrderBy(b => b.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var blob in blobs)
            {
                var offset = blob.HourMicros < micros ? await OffsetOfAsync(blob, micros, ct) : 0;
                await foreach (var record in RecordsFromAsync(blob.Name, offset, _probeBytes, ct))
                {
                    if (record is { Kind: AzureDiagnosticRecord.Kind.Row, Row: { } row } && row.Micros >= micros)
                    {
                        return row.Micros;
                    }
                }
            }
        }
        return null;
    }

    private IEnumerable<string> PrefixesFrom(long hour, long now)
    {
        var day = hour / DayMicros * DayMicros;
        yield return AzureStorageNames.DayPrefix(_prefix, day);
        if (day + DayMicros <= now)
        {
            yield return AzureStorageNames.DayPrefix(_prefix, day + DayMicros);
        }
        if (day + 2 * DayMicros > now)
        {
            yield break;
        }
        var month = AzureStorageNames.Utc(day + 2 * DayMicros);
        for (var m = new DateTime(month.Year, month.Month, 1, 0, 0, 0, DateTimeKind.Utc); Micros(m) <= now; m = m.AddMonths(1))
        {
            yield return AzureStorageNames.MonthPrefix(_prefix, Micros(m));
        }
    }

    public async IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var margin = PgWindowReader.StopMarginMicros;
        var first = (fromMicros - margin) / HourMicros * HourMicros;
        var last = toMicros + margin;
        var blobs = (await ListDaysAsync(first, last, ct))
            .Where(b => b.HourMicros is { } h && h >= first && h <= last)
            .OrderBy(b => b.Name, StringComparer.Ordinal);
        foreach (var blob in blobs)
        {
            Stats.Read(blob.Name);
            var offset = blob.HourMicros < fromMicros - margin ? await OffsetOfAsync(blob, fromMicros - margin, ct) : 0;
            long? before = null;
            await foreach (var record in RecordsFromAsync(blob.Name, offset, _chunkBytes, ct))
            {
                if (record.Kind == AzureDiagnosticRecord.Kind.Unreadable)
                {
                    // It counts in the window of its own time, else of the record before it, else (none before it read)
                    // of the blob's hour: never in every window, or look-back, that reads it.
                    Stats.PassedOver(blob.Name, record.Offset, record.AtMicros ?? before ?? blob.HourMicros, record.Size + 1);
                }
                else if (record is { Kind: AzureDiagnosticRecord.Kind.Row, Row: { } row })
                {
                    yield return new PgFileLine(Lines, row.Line());
                    if (row.Micros > last)
                    {
                        yield break;
                    }
                }
                before = record.AtMicros ?? before;
            }
        }
    }

    /// <summary>The server's blobs of each day from <paramref name="fromMicros"/>'s to <paramref name="toMicros"/>'s.</summary>
    private async Task<List<AzureLogBlob>> ListDaysAsync(long fromMicros, long toMicros, CancellationToken ct)
    {
        var blobs = new List<AzureLogBlob>();
        for (var day = fromMicros / DayMicros * DayMicros; day <= toMicros; day += DayMicros)
        {
            blobs.AddRange(await _blobs.ListAsync(AzureStorageNames.DayPrefix(_prefix, day), ListMax, ct));
        }
        return blobs;
    }

    /// <summary>A byte offset at or before the blob's first record of <paramref name="targetMicros"/>, as <see cref="PgLogDirectory.OffsetOf"/>.</summary>
    private async Task<long> OffsetOfAsync(AzureLogBlob blob, long targetMicros, CancellationToken ct)
    {
        long lo = 0, hi = blob.SizeBytes;
        while (hi - lo > _probeBytes)
        {
            var mid = lo + (hi - lo) / 2;
            var probe = await ReadAsync(blob.Name, mid, _probeBytes, ct);
            if (FirstRowMicros(probe) is { } at && at < targetMicros)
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

    /// <summary>The time of the first whole record of the server in a probe (its first line is a part of one).</summary>
    private long? FirstRowMicros(byte[] probe)
    {
        foreach (var (start, length) in WholeLines(probe, skipFirst: true, lastToo: false))
        {
            if (AzureDiagnosticRecord.Read(probe.AsMemory(start, length), _resourceId, out var row) == AzureDiagnosticRecord.Kind.Row)
            {
                return row!.Micros;
            }
        }
        return null;
    }

    /// <summary>The lines of a range: each that ends in a newline, and with <paramref name="lastToo"/> the one after them.</summary>
    private static IEnumerable<(int Start, int Length)> WholeLines(byte[] bytes, bool skipFirst, bool lastToo)
    {
        var start = 0;
        if (skipFirst)
        {
            var nl = Array.IndexOf(bytes, (byte)'\n');
            if (nl < 0)
            {
                yield break;
            }
            start = nl + 1;
        }
        for (var nl = Array.IndexOf(bytes, (byte)'\n', start); nl >= 0; nl = Array.IndexOf(bytes, (byte)'\n', start))
        {
            if (nl > start)
            {
                yield return (start, nl - start);
            }
            start = nl + 1;
        }
        if (lastToo && start < bytes.Length)
        {
            yield return (start, bytes.Length - start);
        }
    }

    /// <summary>
    /// A line of a blob, as a record: the server's made a row, or one the reader cannot read (unreadable, with the time
    /// it has), or another's. Where it starts in the blob, and its size without its newline.
    /// </summary>
    private readonly record struct BlobRecord(AzureDiagnosticRecord.Kind Kind, AzureLogRow? Row, long? AtMicros, long Offset, long Size);

    /// <summary>
    /// The blob's records from <paramref name="offset"/>, in ranges of <paramref name="rangeBytes"/> (<see cref="RangedLines"/>);
    /// past 0, the first (partial) line is left out, and so is an empty line. One past <see cref="MaxRecordBytes"/> is
    /// passed over as it comes and is unreadable, or another's when its start says so (<see cref="AzureDiagnosticRecord.Head"/>).
    /// </summary>
    private async IAsyncEnumerable<BlobRecord> RecordsFromAsync(string name, long offset, int rangeBytes,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var line in RangedLines.ReadAsync((o, n, c) => ReadAsync(name, o, n, c), offset, rangeBytes, _maxRecordBytes, HeadBytes, ct))
        {
            if (line.Size == 0)
            {
                continue;
            }
            AzureLogRow? row = null;
            var kind = line.Overlong ? AzureDiagnosticRecord.Kind.Unreadable : AzureDiagnosticRecord.Read(line.Bytes, _resourceId, out row);
            long? at = row?.Micros;
            if (kind == AzureDiagnosticRecord.Kind.Unreadable)
            {
                kind = AzureDiagnosticRecord.Head(line.Bytes.Span, _resourceId, out at);
            }
            yield return new BlobRecord(kind, row, at, line.Offset, line.Size);
        }
    }

    private async Task<byte[]> ReadAsync(string name, long offset, int count, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_nextRead > now)
        {
            await _delay(_nextRead - now, ct);
        }
        _nextRead = (_nextRead > now ? _nextRead : now) + _interval;
        Stats.Reads++;
        var bytes = await _blobs.ReadAsync(name, offset, count, ct);
        Stats.Bytes += bytes.Length;
        Runner.TaskHeartbeat.Beat();
        return bytes;
    }

    private static long Micros(DateTime utc) => (utc - DateTime.UnixEpoch).Ticks / 10;
}
