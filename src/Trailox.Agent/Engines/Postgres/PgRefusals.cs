using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Trailox.Agent.Engines.MongoDb;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// Statements the server refused for want of a privilege (SQLSTATE 42501, insufficient_privilege), grouped per minute: one
/// row per minute for each (user, database, client address, application, session, command, statement shape), with the
/// count. Every other ERROR is only counted, per SQLSTATE class.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>🔴 NEVER THE MESSAGE, DETAIL, HINT OR CONTEXT. A refusal's message names only the object, but other errors quote
///   what was typed, a bound parameter too; a DETAIL holds key values; a CONTEXT holds a function's inner statement, and a
///   client can put its bound values there (<c>log_parameter_max_length_on_error</c>). A row carries the code and the shape
///   of the record's STATEMENT (<see cref="PgStatementShape"/>), which masks every value.</item>
/// <item>A record with no STATEMENT (<c>log_min_error_statement</c> above <c>error</c>), or one whose STATEMENT is not one
///   statement as PostgreSQL read it, groups with no shape: who, where and how many stay.</item>
/// <item>A CONTEXT does not make an error someone's own text: the extended protocol adds one to an error in a bound
///   statement, and a statement a function runs adds one. Only a record whose code is read from its message
///   (<see cref="Code"/>) is read for whose its CONTEXT is.</item>
/// <item>The session is part of the key, so a row never spans two sessions.</item>
/// </list>
/// </remarks>
public sealed class PgRefusals
{
    /// <summary>SQLSTATE insufficient_privilege.</summary>
    public const string InsufficientPrivilege = "42501";

    /// <summary>Groups in one minute before new keys go into one <see cref="MinuteAggregator.Other"/> group.</summary>
    public const int GroupCap = 10_000;

    internal const int User = 0, Database = 1, RemoteHost = 2, RemotePort = 3, App = 4, SessionId = 5, Pid = 6, SqlState = 7,
        Command = 8, Shape = 9, Format = 10, Truncated = 11, LabelCount = 12;

    /// <summary>
    /// How PostgreSQL's English messages for insufficient_privilege start, read from its message catalogs (13 to 18):
    /// "permission denied for table t", "must be owner of table t", "new row violates row-level security policy ...".
    /// </summary>
    private static readonly string[] EnglishStarts =
    {
        "permission denied for ", "permission denied to ", "permission denied: ", "must be owner of ", "must be superuser",
        "must be a superuser", "must be member of ", "must be a member of ", "must have ", "only superuser",
        "new row violates row-level security policy", "query would be affected by row-level security policy",
    };

    private readonly MinuteAggregator _minutes;
    private readonly StringBuilder _key = new();
    private long _advancedTo = long.MinValue;

    public PgRefusals(Action<MinuteGroup> emit) =>
        _minutes = new MinuteAggregator(GroupCap, LabelCount, emit, MinuteAggregator.ApiGraceMicros);

    /// <summary>Refused statements taken.</summary>
    public long Records { get; private set; }

    /// <summary>Refusals of a minute already shipped: they open a second row for that minute.</summary>
    public long LateRecords => _minutes.LateLines;

    /// <summary>Refusals past <see cref="GroupCap"/> in their minute, counted in the minute's other row.</summary>
    public long OverflowRecords => _minutes.OverflowLines;

    /// <summary>
    /// An ERROR record's SQLSTATE: the one the log carries (csvlog, jsonlog, a prefix with <c>%e</c>, Azure's Log
    /// Analytics), else 42501 when an English server's message says so and the message is the server's own; else empty.
    /// </summary>
    /// <remarks>
    /// 🔴 A MESSAGE READ FOR ITS CODE MUST BE THE SERVER'S: <c>RAISE EXCEPTION 'permission denied for table t'</c> in a
    ///    function writes that very text, with SQLSTATE P0001 and a CONTEXT whose first line is the function's. A record
    ///    with no CONTEXT, or whose CONTEXT starts with the server's own line (<see cref="PgLogRecord.ServerContext"/>), is
    ///    the server's. With the code in the log there is no doubt.
    /// </remarks>
    public static string Code(PgLogRecord r, bool english)
    {
        if (r.SqlState.Length > 0)
        {
            return IsSqlState(r.SqlState) ? r.SqlState : "";
        }
        return english && (!r.HasContext || r.ServerContext) && SaysInsufficientPrivilege(r.Message) ? InsufficientPrivilege : "";
    }

    /// <summary>
    /// Whether the first line of a CONTEXT is the server's own: a statement a function ran (<c>SQL statement "..."</c>), or
    /// a bound statement's parameters (<c>unnamed portal with parameters: ...</c>, <c>portal "p" parameter $1 = ...</c>).
    /// </summary>
    internal static bool IsServerContext(string firstLine) =>
        firstLine.StartsWith("SQL statement \"", StringComparison.Ordinal)
        || firstLine.StartsWith("unnamed portal ", StringComparison.Ordinal)
        || firstLine.StartsWith("portal \"", StringComparison.Ordinal);

    /// <summary>Five digits or upper-case letters, as PostgreSQL writes a SQLSTATE.</summary>
    internal static bool IsSqlState(string s) => s.Length == 5 && s.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));

    /// <summary>Whether an English message is one PostgreSQL writes for insufficient_privilege.</summary>
    internal static bool SaysInsufficientPrivilege(string message) =>
        message == "permission denied" || EnglishStarts.Any(s => message.StartsWith(s, StringComparison.Ordinal));

    /// <summary>Takes a refused statement: its shape and command, empty when the record has no statement to shape.</summary>
    public void Add(PgLogRecord r, string sqlState, string shape, string command, bool truncated)
    {
        Records++;
        var hash = shape.Length == 0 ? 0 : XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(shape));
        _key.Clear();
        _key.Append(r.User).Append('\u0000').Append(r.Database).Append('\u0000').Append(r.RemoteHost).Append('\u0000')
            .Append(r.ApplicationName ?? PgAuditGroups.NoApp).Append('\u0000').Append(r.SessionId).Append('\u0000')
            .Append(r.Pid.ToString(CultureInfo.InvariantCulture)).Append('\u0000').Append(sqlState).Append('\u0000')
            .Append(command).Append('\u0000').Append(hash.ToString("x16", CultureInfo.InvariantCulture));
        var key = MinuteAggregator.KeyOf(Encoding.UTF8.GetBytes(_key.ToString()));
        var group = _minutes.Group(r.TsMicros, key, out var created);
        if (created)
        {
            var labels = group.Labels;
            labels[User] = r.User;
            labels[Database] = r.Database;
            labels[RemoteHost] = r.RemoteHost;
            labels[RemotePort] = r.RemotePort;
            labels[App] = r.ApplicationName ?? PgAuditGroups.NoApp;
            labels[SessionId] = r.SessionId;
            labels[Pid] = r.Pid.ToString(CultureInfo.InvariantCulture);
            labels[SqlState] = sqlState;
            labels[Command] = command;
            labels[Shape] = shape;
            labels[Format] = PgWindowReader.FormatName(r.Format);
            labels[Truncated] = truncated ? "1" : "";
        }
        group.Add(r.TsMicros);
    }

    /// <summary>The window has reached <paramref name="tsMicros"/>: ship the minutes behind it.</summary>
    public void Advance(long tsMicros)
    {
        // At most once a second of log: the open groups are walked only then.
        if (_advancedTo != long.MinValue && tsMicros - _advancedTo < 1_000_000)
        {
            return;
        }
        _advancedTo = tsMicros;
        _minutes.FlushBefore(tsMicros);
    }

    /// <summary>The window's end: every minute ships.</summary>
    public void Finish() => _minutes.FlushAll();
}
