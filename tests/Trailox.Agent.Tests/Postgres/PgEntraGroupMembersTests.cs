using System.Buffers;
using System.Text;
using System.Text.Json;
using Trailox.Agent.Config;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.MongoDb;
using Trailox.Agent.Engines.Postgres;
using Trailox.Agent.Protocol;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// <c>catalog_entra_group_members</c> (<c>options.entra_group_members: graph</c>): the members of the server's Microsoft
/// Entra groups, from Microsoft Graph, each group closed by its status row; and the probe's <c>entra_group_members</c>.
/// </summary>
public class PgEntraGroupMembersTests
{
    private const string Finance = "0f1e2d3c-4b5a-4968-8776-a5b4c3d2e1f0";
    private const string Hidden = "7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";
    private const string Gone = "8b9c0d1e-2f3a-4b4c-9d5e-6f7a8b9c0d1e";
    private const string Person = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    private const string Nested = "3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f";

    /// <summary>Answers as Microsoft Graph would, from the groups it is given; counts what it was asked.</summary>
    private sealed class FakeGraph : IEntraGraph
    {
        private readonly string[]? _roles;
        private readonly Dictionary<string, (IReadOnlyList<EntraMember>, EntraGroupRead)> _groups;

        public FakeGraph(string[]? roles, Dictionary<string, (IReadOnlyList<EntraMember>, EntraGroupRead)>? groups = null)
        {
            _roles = roles;
            _groups = groups ?? new();
        }

        public List<(string Group, int Max)> Asked { get; } = new();

        public Func<Exception?> Fails { get; init; } = () => null;

        public Func<CancellationToken, Task>? Stall { get; init; }

        public async Task<IReadOnlyList<string>?> RolesAsync(CancellationToken ct)
        {
            if (Stall != null)
            {
                await Stall(ct);
            }
            return Fails() is { } ex ? throw ex : _roles;
        }

        public Task<(IReadOnlyList<EntraMember> Members, EntraGroupRead Read)> MembersAsync(string groupObjectId, int max, CancellationToken ct)
        {
            Asked.Add((groupObjectId, max));
            return Task.FromResult(_groups.TryGetValue(groupObjectId, out var g) ? g : ((IReadOnlyList<EntraMember>)Array.Empty<EntraMember>(), EntraGroupRead.NotFound));
        }
    }

    private static async Task<List<JsonElement>> WriteAsync(IReadOnlyList<PgEntraGroupMembers.Group> groups, IEntraGraph graph, bool cut = false)
    {
        var buffer = new ArrayBufferWriter<byte>();
        await PgEntraGroupMembers.WriteAsync(groups, cut, graph, new RowWriter(new RowSink(buffer)), "2026-01-15", CancellationToken.None);
        return Encoding.UTF8.GetString(buffer.WrittenSpan).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    private static string Row(JsonElement r) => string.Join("|", new[] { "group_role", "group_object_id", "member_object_id", "member_type",
        "member_display_name", "member_upn", "snapshot_date" }.Select(c => r.GetProperty(c).GetString()));

    [Fact]
    public async Task Each_group_ships_its_members_then_its_status()
    {
        var graph = new FakeGraph(new[] { "GroupMember.Read.All" }, new()
        {
            [Finance] = (new[] { new EntraMember(Nested, "group", "finance-nested", ""), new EntraMember(Person, "user", "", "") }, EntraGroupRead.Whole),
            [Hidden] = (Array.Empty<EntraMember>(), EntraGroupRead.Denied),
            [Person] = (Array.Empty<EntraMember>(), EntraGroupRead.Failed),
        });

        var rows = await WriteAsync(new PgEntraGroupMembers.Group[]
        {
            new("finance-readers", Finance), new("board", Hidden), new("old-team", Gone), new("label-without-id", ""), new("huge", Person),
        }, graph);

        Assert.Equal(new[]
        {
            $"finance-readers|{Finance}|{Nested}|group|finance-nested||2026-01-15",
            $"finance-readers|{Finance}|{Person}|user|||2026-01-15",
            $"finance-readers|{Finance}||read|||2026-01-15",
            $"board|{Hidden}||denied|||2026-01-15",
            $"old-team|{Gone}||not_found|||2026-01-15",
            "label-without-id|||not_found|||2026-01-15",
            $"huge|{Person}||failed|||2026-01-15",
        }, rows.Select(Row));
        Assert.All(graph.Asked, a => Assert.Equal(PgEntraGroupMembers.MaxMembersPerGroup, a.Max));
    }

    /// <summary>A group with no members still says it was read: its status row alone.</summary>
    [Fact]
    public async Task A_group_with_no_members_ships_its_read_status_alone()
    {
        var graph = new FakeGraph(new[] { "GroupMember.Read.All" }, new() { [Finance] = (Array.Empty<EntraMember>(), EntraGroupRead.Whole) });

        var rows = await WriteAsync(new PgEntraGroupMembers.Group[] { new("finance-readers", Finance) }, graph);

        Assert.Equal(new[] { $"finance-readers|{Finance}||read|||2026-01-15" }, rows.Select(Row));
    }

    [Fact]
    public async Task A_group_past_its_cap_and_a_server_past_its_groups_say_truncated()
    {
        var graph = new FakeGraph(new[] { "Directory.Read.All" }, new()
        {
            [Finance] = (new[] { new EntraMember(Person, "user", "Dana", "dana@contoso.example") }, EntraGroupRead.Truncated),
        });

        var rows = await WriteAsync(new PgEntraGroupMembers.Group[] { new("finance-readers", Finance) }, graph, cut: true);

        Assert.Equal(new[]
        {
            $"finance-readers|{Finance}|{Person}|user|Dana|dana@contoso.example|2026-01-15",
            $"finance-readers|{Finance}||truncated|||2026-01-15",
            "|||truncated|||2026-01-15",
        }, rows.Select(Row));
    }

    /// <summary>An identity with no permission that reads members: the task fails before any row, as an optional grant not given.</summary>
    [Fact]
    public async Task Without_a_member_permission_the_task_fails_before_any_row()
    {
        var graph = new FakeGraph(new[] { "User.ReadBasic.All" });

        var ex = await Assert.ThrowsAsync<SourceException>(() => WriteAsync(new PgEntraGroupMembers.Group[] { new("finance-readers", Finance) }, graph));

        Assert.True(ex.MissingOptionalGrant);
        Assert.StartsWith("not configured: ", ex.Message);
        Assert.Contains("GroupMember.Read.All", ex.Message);
        Assert.Contains("whole tenant", ex.Message);
        Assert.Empty(graph.Asked);
    }

    /// <summary>A token whose permissions cannot be read does not stop the read: Graph's own answer for each group says.</summary>
    [Fact]
    public async Task A_token_that_cannot_be_read_still_reads_the_groups()
    {
        var graph = new FakeGraph(null, new() { [Finance] = (Array.Empty<EntraMember>(), EntraGroupRead.Denied) });

        var rows = await WriteAsync(new PgEntraGroupMembers.Group[] { new("finance-readers", Finance) }, graph);

        Assert.Equal(new[] { $"finance-readers|{Finance}||denied|||2026-01-15" }, rows.Select(Row));
    }

    [Theory]
    [InlineData(new[] { "GroupMember.Read.All", "User.ReadBasic.All" }, 2, null, "ok", "reads the members of the 2 Microsoft Entra groups")]
    [InlineData(new[] { "GroupMember.Read.All", "User.ReadBasic.All" }, 0, null, "ok", "maps no Microsoft Entra group yet")]
    [InlineData(new[] { "GroupMember.Read.All" }, 1, EntraGroupRead.Whole, "warn", "grant User.ReadBasic.All")]
    [InlineData(new[] { "User.ReadBasic.All" }, 1, null, "warn", "grant it GroupMember.Read.All")]
    [InlineData(new string[0], 3, null, "warn", "the 3 Microsoft Entra groups this server maps")]
    [InlineData(new[] { "GroupMember.Read.All", "User.ReadBasic.All" }, 1, EntraGroupRead.Denied, "warn", "also needs Member.Read.Hidden")]
    [InlineData(null, 1, EntraGroupRead.Denied, "warn", "grant the agent's identity GroupMember.Read.All")]
    [InlineData(new[] { "GroupMember.Read.All", "User.ReadBasic.All" }, 1, EntraGroupRead.Failed, "warn", "ships as failed")]
    [InlineData(null, 1, EntraGroupRead.Whole, "ok", "reads the members of the 1 Microsoft Entra group this server maps")]
    public void The_probe_names_the_missing_permission_and_its_reach(string[]? roles, int groups, EntraGroupRead? first, string status, string said)
    {
        var check = PgProbeChecks.EntraGroupMembers(roles, groups, first);

        Assert.Equal(("entra_group_members", status), (check.Name, check.Status));
        Assert.Contains(said, check.Message);
        if (status == "warn" && first is not (EntraGroupRead.Denied or EntraGroupRead.Failed))
        {
            Assert.Contains("whole tenant", check.Message);
        }
    }

    /// <summary>A Graph that does not answer holds the probe a minute at most, then the check says so.</summary>
    [Fact]
    public async Task A_graph_that_does_not_answer_is_a_warning_not_a_hung_probe()
    {
        var graph = new FakeGraph(new[] { "GroupMember.Read.All" }) { Stall = ct => Task.Delay(Timeout.Infinite, ct) };

        var check = await PgSource.GroupMembersCheckAsync(graph, Array.Empty<PgEntraGroupMembers.Group>(), CancellationToken.None,
            within: TimeSpan.FromMilliseconds(50));

        Assert.Equal(("warn", "group members cannot be read: Microsoft Graph did not answer within 0 s"), (check.Status, check.Message));
        Assert.Equal(TimeSpan.FromSeconds(60), PgSource.GraphProbeTime);
    }

    [Fact]
    public async Task The_probe_reads_one_member_of_the_first_group_and_says_when_graph_fails()
    {
        var graph = new FakeGraph(new[] { "GroupMember.Read.All", "User.ReadBasic.All" }, new() { [Finance] = (Array.Empty<EntraMember>(), EntraGroupRead.Denied) });

        var check = await PgSource.GroupMembersCheckAsync(graph, new PgEntraGroupMembers.Group[] { new("no-id", ""), new("finance-readers", Finance) }, CancellationToken.None);

        Assert.Equal(new[] { (Finance, 1) }, graph.Asked);
        Assert.Equal("warn", check.Status);
        Assert.Contains("403", check.Message);

        var failing = new FakeGraph(Array.Empty<string>()) { Fails = () => new SourceException("Microsoft Graph: no token for the agent's Azure identity (none)") };
        var failed = await PgSource.GroupMembersCheckAsync(failing, Array.Empty<PgEntraGroupMembers.Group>(), CancellationToken.None);
        Assert.Equal(("warn", "group members cannot be read: Microsoft Graph: no token for the agent's Azure identity (none)"), (failed.Status, failed.Message));
    }

    private static EndpointConfig Endpoint(string source, string? members) => new()
    {
        Alias = "orders",
        Engine = "postgres",
        Host = "orders.postgres.database.azure.com",
        Port = 5432,
        Username = "monitor",
        Options = new Dictionary<string, string>(
            new Dictionary<string, string>
            {
                ["log_source"] = source,
                ["azure_subscription"] = "00000000-0000-0000-0000-000000000000",
                ["azure_resource_group"] = "rg-databases",
                ["azure_server"] = "orders",
                ["log_directory"] = "/var/log/postgresql",
            }.Where(kv => source == PostgresEngine.LogSourceFile ? kv.Key is "log_source" or "log_directory" : kv.Key != "log_directory")
            .Concat(members == null ? Array.Empty<KeyValuePair<string, string>>() : new[] { KeyValuePair.Create("entra_group_members", members) })),
    };

    [Theory]
    [InlineData(PostgresEngine.LogSourceAzureFiles, "graph", null)]
    [InlineData(PostgresEngine.LogSourceAzureLogAnalytics, "graph", null)]
    [InlineData(PostgresEngine.LogSourceAzureFiles, "off", null)]
    [InlineData(PostgresEngine.LogSourceAzureFiles, "yes", "options.entra_group_members: graph (read the members")]
    [InlineData(PostgresEngine.LogSourceFile, "graph", "options.entra_group_members: graph only with log_source: azure_files, azure_log_analytics, azure_storage or azure_event_hub")]
    public void The_option_is_graph_or_off_and_only_on_azure(string source, string members, string? problem)
    {
        var problems = new PostgresEngine().Validate(Endpoint(source, members));

        if (problem == null)
        {
            Assert.DoesNotContain(problems, p => p.Contains("entra_group_members", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(problems, p => p.StartsWith(problem, StringComparison.Ordinal));
        }
        // An endpoint with a problem never starts: the option says only what is asked for.
        Assert.Equal(members == "graph", PostgresEngine.GraphGroupMembers(Endpoint(source, members)));
    }

    [Fact]
    public async Task Without_the_option_the_stream_is_not_configured()
    {
        var source = new PgSource(Endpoint(PostgresEngine.LogSourceAzureFiles, null), azure: new NoFiles());
        var task = new AgentTask { ChunkId = "c1", EndpointId = 1, Stream = ProtocolInfo.Streams.CatalogEntraGroupMembers };

        var ex = await Assert.ThrowsAsync<SourceException>(() => source.OpenAsync(task, CancellationToken.None));

        Assert.True(ex.MissingOptionalGrant);
        Assert.Equal("not configured: options.entra_group_members is not graph", ex.Message);
    }

    [Fact]
    public void The_groups_are_read_by_the_label_on_the_roles_oid_and_never_the_tenant()
    {
        Assert.Contains("WHERE l.objoid = r.oid AND l.classoid = 'pg_catalog.pg_authid'::regclass", PgSql.EntraGroups);
        Assert.Contains("WHERE 'type=group' = ANY(e.tokens) AND r.rolname <> ALL($1::text[])", PgSql.EntraGroups);
        Assert.Contains("LIMIT $2", PgSql.EntraGroups);
        Assert.DoesNotContain("tenant", PgSql.EntraGroups);
        // One expression gives the object id to both statements.
        var objectId = PgSql.EntraGroups[(PgSql.EntraGroups.IndexOf("coalesce(", StringComparison.Ordinal))..PgSql.EntraGroups.IndexOf(" AS object_id", StringComparison.Ordinal)];
        Assert.Contains(objectId + " AS entra_object_id", PgSql.Users);
    }

    private sealed class NoFiles : IAzureLogFiles
    {
        public Task<IReadOnlyList<AzureLogFile>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AzureLogFile>>(Array.Empty<AzureLogFile>());

        public Task<byte[]> ReadAsync(AzureLogFile file, long offset, int count, CancellationToken ct) => Task.FromResult(Array.Empty<byte>());
    }
}
