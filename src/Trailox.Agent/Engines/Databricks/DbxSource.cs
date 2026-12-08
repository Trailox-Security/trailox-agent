using System.Net.Http.Headers;
using System.Text.Json;
using Trailox.Agent.Config;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Engines.Databricks;

/// <summary>
/// One Databricks workspace: probes what the principal can see, and turns each task into one
/// statement whose pages are re-emitted as NDJSON straight into the upload - except the service
/// principal directory, which is a listing of the workspace's SCIM API (<see cref="DbxDirectory"/>), and the grant
/// read, which mixes statements and read-only requests (<see cref="DbxGrantRead"/>).
/// </summary>
public sealed class DbxSource : IEngineSource
{
    private readonly DbxStatements _statements;
    private readonly DbxDirectory _directory;
    private readonly EndpointConfig _endpoint;
    private readonly HttpClient _api;
    private readonly DbxAuth _auth;
    private readonly DailyEarliest _earliestCluster = new(TimeProvider.System);

    public DbxSource(HttpClient api, HttpClient links, EndpointConfig endpoint)
    {
        _endpoint = endpoint;
        _api = api;
        _auth = new DbxAuth(api, endpoint.Host, endpoint.Username, endpoint.Password);
        _statements = new DbxStatements(api, links, _auth, endpoint.Host, endpoint.ClusterName);
        _directory = new DbxDirectory(api, _auth, endpoint.Host);
    }

    /// <summary>
    /// Version (soft), whether statement text is readable (fails toward readable: only an
    /// all-redacted sample of at least one row is evidence), whether the audit log is readable
    /// (fails toward unreadable: a stream believed readable would fail every window), and the
    /// oldest rows so Trailox does not plan windows before them.
    /// </summary>
    public async Task<EndpointCaps> ProbeAsync(CancellationToken ct)
    {
        var version = await SoftScalarAsync(DbxRawSelects.ProbeVersion, ct) ?? "unknown";
        var textReadable = await ProbeTextReadableAsync(ct);
        var auditReadable = _endpoint.CollectSessionLog && await ProbeAuditReadableAsync(ct);

        return new EndpointCaps
        {
            Version = version,
            Columns = new List<string>(),
            HasSessionLog = auditReadable,
            TextReadable = textReadable,
            EarliestEventMicros = await SoftLongAsync(DbxRawSelects.ProbeEarliestEvent, ct),
            EarliestSessionMicros = auditReadable ? await SoftLongAsync(DbxRawSelects.ProbeEarliestSession, ct) : 0,
            EarliestClusterMicros = auditReadable ? await _earliestCluster.GetAsync(() => SoftLongAsync(DbxRawSelects.ProbeEarliestCluster, ct)) : 0,
        };
    }

    public async Task<RowStream?> OpenAsync(AgentTask task, CancellationToken ct)
    {
        if (task.Stream == ProtocolInfo.Streams.CatalogServicePrincipals)
        {
            // Not a statement: the directory is a REST listing, and it is read whole first, so a
            // refusal surfaces as a source error before any upload starts.
            var principals = await _directory.ListAsync(ct);
            var listed = new NdjsonRowStream(DbxDirectory.Columns, AsAsync(principals), ct);
            return new RowStream(listed, listed);
        }

        if (task.Stream == ProtocolInfo.Streams.CatalogDirectory)
        {
            // Read whole before the upload starts, like the directory above: the read decides each request from the
            // answers before it.
            var read = new DbxGrantRead(GetAnswerAsync, AllRowsAsync,
                DbxRawSelects.GrantVisibility(_endpoint), DbxRawSelects.GrantCandidates(_endpoint));
            var answers = await read.ReadAsync(DateTime.UtcNow, ct);
            var answered = new NdjsonRowStream(DbxGrantRead.Columns, AsAsync(answers), ct);
            return new RowStream(answered, answered);
        }

        var sql = DbxRawSelects.ForTask(_endpoint, task);
        if (sql == null)
        {
            return null;
        }
        // The statement settles here, so a refusal surfaces as a source error before any upload
        // starts; only the paging happens while the gateway reads.
        var result = await _statements.ExecuteAsync(sql, ct);
        var body = new NdjsonRowStream(result.Columns, _statements.RowsAsync(result, ct), ct);
        return new RowStream(body, body);
    }

    /// <summary>
    /// One read-only GET on the workspace, as this principal: its status and body. A request that got no answer is
    /// status 0 with the reason; only signing in failing, or the task being cancelled, throws.
    /// </summary>
    private async Task<DbxGrantRead.Answer> GetAnswerAsync(string pathAndQuery, CancellationToken ct)
    {
        var token = await _auth.TokenAsync(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{_endpoint.Host}{pathAndQuery}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _api.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return response.IsSuccessStatusCode
                ? new DbxGrantRead.Answer((int)response.StatusCode, body)
                : new DbxGrantRead.Answer((int)response.StatusCode, DbxGrantRead.Trim(body));
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new DbxGrantRead.Answer(0, DbxGrantRead.Trim(ex.Message));
        }
    }

    /// <summary>Every row of one statement, each a JSON array. Throws when the statement fails.</summary>
    private async Task<IReadOnlyList<JsonElement>> AllRowsAsync(string sql, CancellationToken ct)
    {
        var result = await _statements.ExecuteAsync(sql, ct);
        var rows = new List<JsonElement>();
        await foreach (var row in _statements.RowsAsync(result, ct))
        {
            rows.Add(row);
        }
        return rows;
    }

    private async Task<bool> ProbeTextReadableAsync(CancellationToken ct)
    {
        try
        {
            var result = await _statements.ExecuteAsync(DbxRawSelects.ProbeTextRedaction, ct);
            await foreach (var row in _statements.RowsAsync(result, ct))
            {
                var sampled = AsLong(row, 0);
                var redacted = AsLong(row, 1);
                return !(sampled > 0 && redacted == sampled);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }

    private async Task<bool> ProbeAuditReadableAsync(CancellationToken ct)
    {
        try
        {
            await _statements.ScalarAsync(DbxRawSelects.ProbeAudit, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<string?> SoftScalarAsync(string sql, CancellationToken ct)
    {
        try
        {
            return await _statements.ScalarAsync(sql, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<long> SoftLongAsync(string sql, CancellationToken ct) =>
        long.TryParse(await SoftScalarAsync(sql, ct), out var n) ? n : 0;

    private static async IAsyncEnumerable<System.Text.Json.JsonElement> AsAsync(IReadOnlyList<System.Text.Json.JsonElement> rows)
    {
        foreach (var row in rows)
        {
            yield return row;
        }
        await Task.CompletedTask;
    }

    private static long AsLong(System.Text.Json.JsonElement row, int index) =>
        row.ValueKind == System.Text.Json.JsonValueKind.Array && row.GetArrayLength() > index && long.TryParse(row[index].ToString(), out var n) ? n : 0;

    /// <summary>
    /// The oldest cluster row (agent 1.27.0), read again only once a day. Only the cluster stream's first windows use it,
    /// and the read scans the account's whole audit log, where verbose audit logs make commands most of the
    /// rows: hourly, it would be 24 full scans a day on the customer's warehouse. A failed read (0) keeps the last value.
    /// </summary>
    internal sealed class DailyEarliest(TimeProvider clock)
    {
        internal static readonly TimeSpan Every = TimeSpan.FromDays(1);

        private long _micros;
        private DateTimeOffset? _attemptedAt;

        public async Task<long> GetAsync(Func<Task<long>> read)
        {
            var now = clock.GetUtcNow();
            if (_attemptedAt is { } at && now - at < Every)
            {
                return _micros;
            }
            _attemptedAt = now;
            var value = await read();
            if (value > 0)
            {
                _micros = value;
            }
            return _micros;
        }
    }
}
