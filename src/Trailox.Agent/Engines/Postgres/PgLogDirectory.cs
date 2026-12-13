using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>One log file: its name, the time in its name, when it was last written, and its format.</summary>
public sealed record PgLogFile(string Name, long? StartMicros, long LastWrittenMicros, long Size, PgLogFormat Format);

/// <summary>What a log file's name says: when the file starts, and its format.</summary>
public static class PgLogFileNames
{
    // postgresql-2026-10-22_061000.log/.csv/.json (PostgreSQL's default name), postgresql.log.2026-10-22-0610 and
    // postgresql.log.2026-10-22-06 (RDS), postgresql.log.2026-10-22 (RDS, daily). [0-9], not \d: \d takes the digits of
    // every script, which int.Parse refuses, and PostgreSQL writes only ASCII ones.
    private static readonly Regex Time = new(@"([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[_-]([0-9]{2})([0-9]{2})?([0-9]{2})?)?(?=\.(?:log|csv|json)$|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Azure Database for PostgreSQL's server log download: postgresql_2026_01_15_10_00_00.log.
    private static readonly Regex AzureTime = new(@"([0-9]{4})_([0-9]{2})_([0-9]{2})_([0-9]{2})_([0-9]{2})_([0-9]{2})(?=\.log$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The time in the name, UTC, in microseconds; null for a name with no date (Red Hat's <c>postgresql-Mon.log</c>).</summary>
    public static long? StartMicros(string name)
    {
        var m = Time.Match(name);
        if (!m.Success && !(m = AzureTime.Match(name)).Success)
        {
            return null;
        }
        int Part(int group) => m.Groups[group].Success ? int.Parse(m.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 0;
        try
        {
            var at = new DateTime(Part(1), Part(2), Part(3), Part(4), Part(5), Part(6), DateTimeKind.Utc);
            return (at - DateTime.UnixEpoch).Ticks / 10;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static PgLogFormat FormatOf(string name) =>
        name.EndsWith(".csv", StringComparison.Ordinal) ? PgLogFormat.Csv
        : name.EndsWith(".json", StringComparison.Ordinal) ? PgLogFormat.Json
        : PgLogFormat.Stderr;

    /// <summary>
    /// The files that can hold records of [<paramref name="startMicros"/>, <paramref name="endMicros"/>), in order, in
    /// one format: jsonlog before csvlog before stderr, chosen among the files of the window (after an upgrade to 15,
    /// the older windows are csvlog; with the logging collector on, a stderr file can sit beside the others and hold only
    /// what bypassed the logger). A file covers [the time in its name, its last write]. The files that start up to
    /// <paramref name="marginMicros"/> after the window's end are kept too: the logging collector rotates on its own
    /// timer, so a record stamped just before a rotation can be in the next file.
    /// </summary>
    public static IReadOnlyList<PgLogFile> ForWindow(IEnumerable<PgLogFile> files, long startMicros, long endMicros, long marginMicros)
    {
        var candidates = files
            .Where(f => f.LastWrittenMicros >= startMicros && (f.StartMicros ?? long.MinValue) <= endMicros + marginMicros)
            .ToList();
        var format = candidates.Any(f => f.Format == PgLogFormat.Json) ? PgLogFormat.Json
            : candidates.Any(f => f.Format == PgLogFormat.Csv) ? PgLogFormat.Csv
            : PgLogFormat.Stderr;
        return candidates
            .Where(f => f.Format == format)
            .OrderBy(f => f.StartMicros ?? long.MinValue)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>One line of a log, and the file it came from.</summary>
public readonly record struct PgFileLine(string File, string Text);

/// <summary>A server's stderr log as lines over time, for a look-back before a window (<see cref="PgSessionMap"/>).</summary>
public interface IPgLogLines
{
    /// <summary>
    /// The lines from shortly before <paramref name="fromMicros"/> (records of one second can be out of order) up to
    /// and including the first line past <paramref name="toMicros"/>, in order.
    /// </summary>
    /// <param name="timeOf">The time of a line that starts a record; null for any other line.</param>
    IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf, CancellationToken ct);
}

/// <summary>
/// A self-managed server's log directory, mounted read-only in the agent's container. The agent only lists and reads
/// it, where the server, or whatever saves its stderr, writes it.
/// </summary>
public sealed class PgLogDirectory : IPgLogLines
{
    /// <summary>What one step of <see cref="OffsetOf"/> reads to find a line's time.</summary>
    internal const int ProbeBytes = 64 * 1024;

    private readonly string _path;
    private readonly int _probeBytes;

    /// <param name="probeBytes">What one step of <see cref="OffsetOf"/> reads; smaller in tests.</param>
    public PgLogDirectory(string path, int probeBytes = ProbeBytes)
    {
        _path = path;
        _probeBytes = probeBytes;
    }

    /// <summary>Every log file in the directory (not its subdirectories). Compressed copies (logrotate's .gz) are not read.</summary>
    public IReadOnlyList<PgLogFile> List()
    {
        try
        {
            return new DirectoryInfo(_path).EnumerateFiles()
                .Where(f => IsLogName(f.Name))
                .Select(f => new PgLogFile(f.Name, PgLogFileNames.StartMicros(f.Name), Micros(f.LastWriteTimeUtc), f.Length,
                    PgLogFileNames.FormatOf(f.Name)))
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            throw new SourceException($"the log directory {_path} does not exist in the agent's container: "
                + "mount the server's log directory there (options.log_directory)");
        }
        catch (UnauthorizedAccessException)
        {
            throw new SourceException($"the agent cannot list {_path}: give the directory the agent's group with mode 2750");
        }
    }

    /// <summary>The file, opened for reading while PostgreSQL may still write to it or rotate it away.</summary>
    public Stream Open(PgLogFile file)
    {
        try
        {
            return new FileStream(Path.Combine(_path, file.Name), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan | FileOptions.Asynchronous);
        }
        catch (UnauthorizedAccessException)
        {
            throw new SourceException($"the agent cannot read {file.Name}: set log_file_mode = '0640', give the directory the agent's "
                + "group, and rotate once (SELECT pg_rotate_logfile()), because a new file mode reaches only the next file");
        }
    }

    /// <summary>
    /// The last <paramref name="bytes"/> of a jsonlog or stderr file as lines, the first partial line left out, when
    /// they reach back before <paramref name="beforeMicros"/>; null otherwise (then the file is read from its start).
    /// csvlog is never read so: a record can span lines, so a line start is not a record start. Lines end at LF only, as
    /// in <see cref="LinesFromAsync"/>: a bare CR is part of its line.
    /// </summary>
    public IReadOnlyList<string>? Tail(PgLogFile file, int bytes, long beforeMicros)
    {
        if (file.Format == PgLogFormat.Csv || file.Size <= bytes)
        {
            return null;
        }
        using var stream = Open(file);
        stream.Seek(-bytes, SeekOrigin.End);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = reader.ReadToEnd().Split('\n').Skip(1).ToList();
        if (lines is [.., ""])
        {
            lines.RemoveAt(lines.Count - 1);
        }
        var first = lines.Select(l => file.Format == PgLogFormat.Json ? JsonTime(l) : PgWindowReader.StderrTime(l))
            .FirstOrDefault(t => t != null);
        return first != null && first < beforeMicros ? lines : null;
    }

    /// <summary>The first <paramref name="bytes"/> of a file as text, for a startup line near its start; "" when it cannot be read.</summary>
    public string Head(PgLogFile file, int bytes)
    {
        try
        {
            using var stream = Open(file);
            var buffer = new byte[Math.Min(bytes, Math.Max(file.Size, 0))];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or SourceException)
        {
            return "";
        }
    }

    /// <summary>
    /// Where to start reading a stderr file for records from <paramref name="targetMicros"/> on: a byte offset at or before
    /// the first line of that time, found by halving the file on the times of its lines. A step that finds no time
    /// (one line longer than <see cref="ProbeBytes"/>) looks earlier, so the offset is never past the target.
    /// </summary>
    public long OffsetOf(PgLogFile file, long targetMicros, Func<string, long?> timeOf)
    {
        using var stream = Open(file);
        long lo = 0, hi = stream.Length;
        var buffer = new byte[_probeBytes];
        while (hi - lo > _probeBytes)
        {
            var mid = lo + (hi - lo) / 2;
            stream.Seek(mid, SeekOrigin.Begin);
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (FirstTime(buffer.AsSpan(0, read), timeOf) is { } at && at < targetMicros)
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

    /// <summary>The time of the first whole line in <paramref name="bytes"/> that starts a record; null when none does.</summary>
    internal static long? FirstTime(ReadOnlySpan<byte> bytes, Func<string, long?> timeOf)
    {
        var nl = bytes.IndexOf((byte)'\n');
        while (nl >= 0)
        {
            bytes = bytes[(nl + 1)..];
            nl = bytes.IndexOf((byte)'\n');
            if (nl < 0)
            {
                return null;
            }
            if (timeOf(Encoding.UTF8.GetString(bytes[..nl]).TrimEnd('\r')) is { } at)
            {
                return at;
            }
        }
        return null;
    }

    /// <summary>The lines of one file from <paramref name="offset"/>; past 0, the first (partial) line is left out.</summary>
    public async IAsyncEnumerable<string> LinesFromAsync(PgLogFile file, long offset,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var stream = Open(file);
        stream.Seek(offset, SeekOrigin.Begin);
        using var lines = new Trailox.Agent.Engines.MongoDb.LogLines(stream, gzip: false);
        var skip = offset > 0;
        while (await lines.FillAsync(ct))
        {
            while (lines.TryReadLine(out var span))
            {
                if (skip)
                {
                    skip = false;
                    continue;
                }
                yield return Encoding.UTF8.GetString(span);
            }
        }
    }

    public async IAsyncEnumerable<PgFileLine> LinesAsync(long fromMicros, long toMicros, Func<string, long?> timeOf,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var margin = PgWindowReader.StopMarginMicros;
        foreach (var file in PgLogFileNames.ForWindow(List(), fromMicros, toMicros, margin).Where(f => f.Format == PgLogFormat.Stderr))
        {
            var offset = (file.StartMicros ?? long.MinValue) < fromMicros ? OffsetOf(file, fromMicros - margin, timeOf) : 0;
            await foreach (var line in LinesFromAsync(file, offset, ct))
            {
                yield return new PgFileLine(file.Name, line);
                if (timeOf(line) is { } at && at > toMicros + margin)
                {
                    yield break;
                }
            }
        }
    }

    /// <summary>The time of a jsonlog line, read from its <c>timestamp</c> key without parsing the line.</summary>
    private static long? JsonTime(string line)
    {
        const string key = "\"timestamp\":\"";
        var at = line.IndexOf(key, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }
        var start = at + key.Length;
        var end = line.IndexOf('"', start);
        return end < 0 ? null : PgTime.Micros(line.AsSpan(start, end - start));
    }

    private static bool IsLogName(string name) =>
        !name.StartsWith('.') && (name.EndsWith(".log", StringComparison.Ordinal) || name.EndsWith(".csv", StringComparison.Ordinal)
            || name.EndsWith(".json", StringComparison.Ordinal) || name.StartsWith("postgresql.log.", StringComparison.Ordinal));

    private static long Micros(DateTime utc) => (utc - DateTime.UnixEpoch).Ticks / 10;
}
