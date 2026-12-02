using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Text;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// The primary's lines of one window, so that a replica's copy of them is not read as the replica's own (1.25.0).
/// </summary>
/// <remarks>
/// 🔴 AN AZURE READ REPLICA'S LOG BEGINS WITH ITS PRIMARY'S: Azure's log download for a new replica lists, beside the
///    replica's own file of the hour it was made, a second file of the same name that holds the primary's lines of that
///    hour up to the replica's creation, line for line (measured: 652 of 652 lines, the 12 minutes before the replica
///    was made, identical to the primary's). Read as the replica's, they would
///    ship every sign-in and statement of that stretch twice, the second time as the replica's.
///    A line of Azure's prefix (<c>%t-%c-</c>) holds its time to the second and its session's start and pid, so the same
///    text on two servers is the same line: a replica's line whose text the primary wrote in the window is skipped, with
///    the lines that continue it. The primary is read first in each window (<see cref="PgSource"/>).
/// </remarks>
internal sealed class AzurePrimaryCopy
{
    private readonly HashSet<UInt128> _primary = new();

    private static UInt128 Key(string text) => XxHash128.HashToUInt128(Encoding.UTF8.GetBytes(text));

    /// <summary>The primary's log, each record's first line remembered as it is read.</summary>
    public IAzureLog Recording(IAzureLog primary, Func<string, long?> timeOf) => new Recorder(primary, this, timeOf);

    /// <summary>A replica's log without the primary's lines in it.</summary>
    public IAzureLog Without(IAzureLog replica, Func<string, long?> timeOf) => new Filter(replica, this, timeOf);

    private sealed class Recorder : IAzureLog
    {
        private readonly IAzureLog _inner;
        private readonly AzurePrimaryCopy _copy;
        private readonly Func<string, long?> _timeOf;

        public Recorder(IAzureLog inner, AzurePrimaryCopy copy, Func<string, long?> timeOf) => (_inner, _copy, _timeOf) = (inner, copy, timeOf);

        public AzureReadStats Stats => _inner.Stats;

        public Task<long?> OldestMicrosAsync(CancellationToken ct) => _inner.OldestMicrosAsync(ct);

        public async IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var line in _inner.LinesAsync(fromMicros, toMicros, timeOf, ct))
            {
                if (_timeOf(line.Text) != null)
                {
                    _copy._primary.Add(Key(line.Text));
                }
                yield return line;
            }
        }
    }

    private sealed class Filter : IAzureLog
    {
        private readonly IAzureLog _inner;
        private readonly AzurePrimaryCopy _copy;
        private readonly Func<string, long?> _timeOf;

        public Filter(IAzureLog inner, AzurePrimaryCopy copy, Func<string, long?> timeOf) => (_inner, _copy, _timeOf) = (inner, copy, timeOf);

        public AzureReadStats Stats => _inner.Stats;

        public Task<long?> OldestMicrosAsync(CancellationToken ct) => _inner.OldestMicrosAsync(ct);

        public async IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var skipping = false;
            await foreach (var line in _inner.LinesAsync(fromMicros, toMicros, timeOf, ct))
            {
                // A continuation line goes where the line it continues goes.
                if (_timeOf(line.Text) != null)
                {
                    skipping = _copy._primary.Contains(Key(line.Text));
                }
                if (!skipping)
                {
                    yield return line;
                }
            }
        }
    }
}
