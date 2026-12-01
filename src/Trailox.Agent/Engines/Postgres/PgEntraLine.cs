using System.Text.RegularExpressions;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// Azure's own line for a sign-in with a Microsoft Entra token (Azure Database for PostgreSQL flexible server), written
/// in the session after <c>connection received:</c> and before PostgreSQL's <c>connection authenticated:</c>. It names
/// the role signed in to and whose token it was, in one of two shapes (measured on PostgreSQL 17):
/// <list type="bullet">
/// <item>a user: <c>role=&lt;role&gt; UPN=&lt;upn&gt; role_oid=&lt;oid&gt;, token_oid=&lt;oid&gt;, unique_name=&lt;...&gt;</c>.
///   Under a Microsoft Entra group's role, <c>UPN</c> and <c>token_oid</c> are the member's and <c>role_oid</c> is the
///   group's: PostgreSQL's own lines name only the group's role;</item>
/// <item>a service principal: <c>role=&lt;role&gt; appid=&lt;application id&gt; oid=&lt;object id&gt;</c>.</item>
/// </list>
/// The row keeps the line whole, and its user is the role.
/// </summary>
/// <remarks>
/// 🔴 ANY SIGNED-IN USER CAN WRITE THE SAME TEXT (<c>RAISE LOG</c>), and the line says who is behind a session. Azure's
///    own is written before its session signs in, and from no function. So a line that comes after its session's sign-in
///    (<see cref="PgSessionMap"/>), has a CONTEXT, or names another role than its prefix's user is not Azure's
///    (<see cref="Of"/>).
/// </remarks>
public static class PgEntraLine
{
    public const string Start = "Microsoft Entra ID connection authorized: ";

    /// <summary>What a record of this kind is, as far as the record shows.</summary>
    public enum Verdict
    {
        /// <summary>Azure's: its user is the role it names, and it has no CONTEXT.</summary>
        Azure,

        /// <summary>Someone's own text: written from inside a function, or naming another role than its user.</summary>
        Forged,

        /// <summary>
        /// It cannot be told whose it is: its session's start was not read (so neither whether the session had signed in
        /// already), or it names no role.
        /// </summary>
        Unverified,
    }

    // The role is the name the client signed in with, up to the field that follows it.
    private static readonly Regex RoleField = new(@"^Microsoft Entra ID connection authorized: role=(?<r>.+?) (?:UPN|appid)=",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>The role the line names; null when it has no <c>role=</c> followed by <c>UPN=</c> or <c>appid=</c>.</summary>
    public static string? Role(string message) => RoleField.Match(message) is { Success: true } m ? m.Groups["r"].Value : null;

    /// <summary>
    /// Whether the record is Azure's line, by its CONTEXT and by its user: the one its prefix or format names, or the role
    /// the session map gave it once it placed the line before its session's sign-in.
    /// </summary>
    public static Verdict Of(PgLogRecord r)
    {
        if (r.HasContext)
        {
            return Verdict.Forged;
        }
        if (Role(r.Message) is not { } role || r.User.Length == 0 || r.User == PgSessionMap.Unknown)
        {
            return Verdict.Unverified;
        }
        return role == r.User ? Verdict.Azure : Verdict.Forged;
    }
}
