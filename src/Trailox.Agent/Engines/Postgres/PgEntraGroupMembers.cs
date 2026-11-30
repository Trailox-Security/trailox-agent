using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Runner;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// <c>catalog_entra_group_members</c> (<c>options.entra_group_members: graph</c>): the members of the Microsoft Entra
/// groups the server maps (its roles whose Azure label says <c>type=group</c>, <see cref="PgSql.EntraGroups"/>), read
/// from Microsoft Graph (<see cref="IEntraGraph"/>). Only those groups are read.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Each group's members are its member rows, then one status row: <c>member_type</c> <c>read</c> (every member
///   read: with no member rows, the group has none), <c>truncated</c> (past <see cref="MaxMembersPerGroup"/>),
///   <c>not_found</c>, <c>denied</c> or <c>failed</c> (<see cref="EntraGroupRead"/>), and every <c>member_</c> column ''.
///   A group with no status row was not read.</item>
/// <item>Past <see cref="MaxGroups"/> groups the stream ends with one row of <c>member_type</c> <c>truncated</c> and no
///   group, as the other catalog streams' <c>truncated</c> row.</item>
/// <item>An identity that holds no permission that reads members fails the task before any row: the customer chose
///   not to give it, as with any optional grant.</item>
/// </list>
/// </remarks>
public static class PgEntraGroupMembers
{
    public const int MaxGroups = 1_000;
    public const int MaxMembersPerGroup = 50_000;

    public const string Read = "read";
    public const string Truncated = "truncated";
    public const string NotFound = "not_found";
    public const string Denied = "denied";
    public const string Failed = "failed";

    /// <summary>A group role of the server and its group's object id (lower case).</summary>
    public sealed record Group(string Role, string ObjectId);

    public static async Task WriteAsync(IReadOnlyList<Group> groups, bool cut, IEntraGraph graph, RowWriter output, string date, CancellationToken ct)
    {
        if (!EntraGraphPermissions.ReadsMembers(await graph.RolesAsync(ct)))
        {
            throw new SourceException("not configured: the agent's Azure identity has no Microsoft Graph application permission that reads group "
                + "members. Grant it GroupMember.Read.All, which an administrator consents to for the whole tenant: it reads the membership "
                + "of every group there, though the agent reads only the groups the server maps") { MissingOptionalGrant = true };
        }
        foreach (var group in groups)
        {
            var (members, read) = await graph.MembersAsync(group.ObjectId, MaxMembersPerGroup, ct);
            foreach (var m in members)
            {
                Row(output.Sink, group, m.ObjectId, m.Type, m.DisplayName, m.Upn, date);
            }
            Row(output.Sink, group, "", Status(read), "", "", date);
            await output.FlushAsync(ct);
            TaskHeartbeat.Beat();
        }
        if (cut)
        {
            Row(output.Sink, new Group("", ""), "", Truncated, "", "", date);
        }
        await output.FlushAsync(ct);
    }

    internal static string Status(EntraGroupRead read) => read switch
    {
        EntraGroupRead.Whole => Read,
        EntraGroupRead.Truncated => Truncated,
        EntraGroupRead.NotFound => NotFound,
        EntraGroupRead.Denied => Denied,
        _ => Failed,
    };

    private static void Row(RowSink sink, Group group, string memberId, string type, string name, string upn, string date)
    {
        var w = sink.Writer;
        w.WriteStartObject();
        w.WriteString("group_role"u8, group.Role);
        w.WriteString("group_object_id"u8, group.ObjectId);
        w.WriteString("member_object_id"u8, memberId);
        w.WriteString("member_type"u8, type);
        w.WriteString("member_display_name"u8, name);
        w.WriteString("member_upn"u8, upn);
        w.WriteString("snapshot_date"u8, date);
        w.WriteEndObject();
        sink.EndRow();
    }
}
