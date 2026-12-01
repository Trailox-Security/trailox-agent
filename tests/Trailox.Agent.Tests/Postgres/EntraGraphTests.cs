using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Trailox.Agent.Engines;
using Trailox.Agent.Engines.Postgres;

namespace Trailox.Agent.Tests.Postgres;

/// <summary>
/// The members of a Microsoft Entra group from Microsoft Graph (<see cref="GraphEntra"/>), from answers in the shapes Graph
/// gave an application with <c>GroupMember.Read.All</c> alone and with <c>User.ReadBasic.All</c> added.
/// </summary>
public class EntraGraphTests
{
    private const string Group = "0f1e2d3c-4b5a-4968-8776-a5b4c3d2e1f0";
    private const string Nested = "3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f";
    private const string Person = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    private const string Service = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e";
    private const string Members = $"https://graph.microsoft.com/v1.0/groups/{Group}/transitiveMembers?$select=id,displayName,userPrincipalName&$top=999";

    /// <summary>With <c>GroupMember.Read.All</c> alone: a user member with its object id only, a group member with its name.</summary>
    private static readonly string IdsOnly = $$"""
        {"@odata.context":"https://graph.microsoft.com/v1.0/$metadata#directoryObjects(id,displayName,userPrincipalName)","value":[
          {"@odata.type":"#microsoft.graph.group","id":"{{Nested}}","displayName":"finance-nested"},
          {"@odata.type":"#microsoft.graph.user","id":"{{Person}}","displayName":null,"userPrincipalName":null}]}
        """;

    /// <summary>With <c>User.ReadBasic.All</c> too: the user's name and UPN.</summary>
    private static readonly string WithNames = $$"""
        {"@odata.context":"https://graph.microsoft.com/v1.0/$metadata#directoryObjects(id,displayName,userPrincipalName)","value":[
          {"@odata.type":"#microsoft.graph.group","id":"{{Nested}}","displayName":"finance-nested"},
          {"@odata.type":"#microsoft.graph.user","id":"{{Person}}","displayName":"Dana","userPrincipalName":"dana@contoso.example"}]}
        """;

    private sealed class Token : TokenCredential
    {
        private readonly string _token;

        public Token(params string[] roles)
        {
            static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            _token = Part("""{"alg":"none"}""") + "." + Part(JsonSerializer.Serialize(new { oid = Service, roles })) + ".sig";
        }

        public List<string> Scopes { get; } = new();

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(_token, DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Scopes.AddRange(requestContext.Scopes);
            return new ValueTask<AccessToken>(GetToken(requestContext, cancellationToken));
        }
    }

    /// <summary>Answers each request in turn, the last answer from then on, and keeps where each went and its token.</summary>
    private sealed class Api : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _answers;

        public Api(params Func<HttpResponseMessage>[] answers) => _answers = new Queue<Func<HttpResponseMessage>>(answers);

        public List<(string Url, string? Auth)> Sent { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!.OriginalString, request.Headers.Authorization?.Scheme));
            return Task.FromResult((_answers.Count > 1 ? _answers.Dequeue() : _answers.Peek())());
        }
    }

    private static Func<HttpResponseMessage> Json(HttpStatusCode status, string body, TimeSpan? retryAfter = null) => () =>
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (retryAfter is { } wait)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
        }
        return response;
    };

    private static GraphEntra Graph(Api api, List<TimeSpan>? waits = null, Token? token = null) =>
        new(new HttpClient(api), token ?? new Token("GroupMember.Read.All"), (wait, _) => { waits?.Add(wait); return Task.CompletedTask; });

    [Fact]
    public async Task With_the_member_permission_alone_a_user_comes_with_its_object_id_only()
    {
        var api = new Api(Json(HttpStatusCode.OK, IdsOnly));
        var token = new Token("GroupMember.Read.All");

        var (members, read) = await Graph(api, token: token).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal(EntraGroupRead.Whole, read);
        Assert.Equal(new[] { new EntraMember(Nested, "group", "finance-nested", ""), new EntraMember(Person, "user", "", "") }, members);
        Assert.Equal(new[] { (Members, (string?)"Bearer") }, api.Sent);
        Assert.Equal(new[] { GraphEntra.Scope }, token.Scopes);
    }

    [Fact]
    public async Task With_user_read_basic_a_user_comes_with_its_name_and_upn()
    {
        var (members, _) = await Graph(new Api(Json(HttpStatusCode.OK, WithNames))).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Contains(new EntraMember(Person, "user", "Dana", "dana@contoso.example"), members);
    }

    /// <summary>Not measured, read as Graph documents them: a service principal, a guest, a device, and a type it may add.</summary>
    [Fact]
    public async Task Every_member_type_is_kept_and_an_unknown_one_reads_other()
    {
        var page = $$"""
            {"value":[
              {"@odata.type":"#microsoft.graph.servicePrincipal","id":"{{Service}}","displayName":"analytics-app"},
              {"@odata.type":"#microsoft.graph.user","id":"{{Person}}","displayName":"Guest","userPrincipalName":"guest_fabrikam.example#EXT#@contoso.onmicrosoft.com"},
              {"@odata.type":"#microsoft.graph.device","id":"4d5e6f7a-8b9c-4d0e-9f1a-2b3c4d5e6f7a","displayName":"kiosk-7"},
              {"@odata.type":"#microsoft.graph.somethingNew","id":"5e6f7a8b-9c0d-4e1f-8a2b-3c4d5e6f7a8b"},
              {"id":"6f7a8b9c-0d1e-4f2a-9b3c-4d5e6f7a8b9c"}]}
            """;

        var (members, _) = await Graph(new Api(Json(HttpStatusCode.OK, page))).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal(new[] { "servicePrincipal", "user", "device", "other", "other" }, members.Select(m => m.Type));
        Assert.Equal("guest_fabrikam.example#EXT#@contoso.onmicrosoft.com", members[1].Upn);
        Assert.Equal(("analytics-app", ""), (members[0].DisplayName, members[0].Upn));
    }

    [Fact]
    public async Task Pages_are_followed_by_their_next_link()
    {
        var next = $"https://graph.microsoft.com/v1.0/groups/{Group}/transitiveMembers?$select=id,displayName,userPrincipalName&$top=999&$skiptoken=X1";
        var first = $$"""{"value":[{"@odata.type":"#microsoft.graph.group","id":"{{Nested}}","displayName":"finance-nested"}],"@odata.nextLink":"{{next}}"}""";
        var api = new Api(Json(HttpStatusCode.OK, first), Json(HttpStatusCode.OK, $$"""{"value":[{"@odata.type":"#microsoft.graph.user","id":"{{Person}}"}]}"""));

        var (members, read) = await Graph(api).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal((EntraGroupRead.Whole, 2), (read, members.Count));
        Assert.Equal(new[] { Members, next }, api.Sent.Select(s => s.Url));
    }

    /// <summary>🔴 The token goes to graph.microsoft.com only: a next link anywhere else is not followed, and the group fails.</summary>
    [Theory]
    [InlineData("https://graph.example/v1.0/groups/x/transitiveMembers?$skiptoken=1")]
    [InlineData("http://graph.microsoft.com/v1.0/groups/x/transitiveMembers?$skiptoken=1")]
    [InlineData("https://graph.microsoft.com.example/v1.0/x")]
    [InlineData("/v1.0/groups/x/transitiveMembers")]
    public async Task A_next_link_to_another_host_is_refused(string next)
    {
        var first = $$"""{"value":[{"@odata.type":"#microsoft.graph.user","id":"{{Person}}"}],"@odata.nextLink":"{{next}}"}""";
        var api = new Api(Json(HttpStatusCode.OK, first));

        var (members, read) = await Graph(api).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal((EntraGroupRead.Failed, 0), (read, members.Count));
        Assert.Single(api.Sent);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":"Request_ResourceNotFound","message":"Resource does not exist"}}""", EntraGroupRead.NotFound)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges to complete the operation."}}""", EntraGroupRead.Denied)]
    public async Task A_group_gone_or_refused_is_said_not_thrown(HttpStatusCode status, string body, EntraGroupRead expected)
    {
        var (members, read) = await Graph(new Api(Json(status, body))).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal(expected, read);
        Assert.Empty(members);
    }

    [Fact]
    public async Task A_throttled_read_waits_as_graph_asks_then_fails_the_task_after_three_more()
    {
        var waits = new List<TimeSpan>();
        var throttled = Json(HttpStatusCode.TooManyRequests, """{"error":{"code":"TooManyRequests"}}""", TimeSpan.FromSeconds(7));
        var (members, _) = await Graph(new Api(throttled, Json(HttpStatusCode.OK, IdsOnly)), waits).MembersAsync(Group, 50_000, CancellationToken.None);
        Assert.Equal(2, members.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(7) }, waits);

        waits.Clear();
        var api = new Api(Json(HttpStatusCode.ServiceUnavailable, "{}"));
        var ex = await Assert.ThrowsAsync<SourceException>(() => Graph(api, waits).MembersAsync(Group, 50_000, CancellationToken.None));
        Assert.Equal(GraphEntra.Retries + 1, api.Sent.Count);
        Assert.Equal(new[] { 10, 20, 30 }, waits.Select(w => (int)w.TotalSeconds));
        Assert.Contains("503", ex.Message);
    }

    [Fact]
    public async Task A_long_retry_after_is_kept_within_a_minute()
    {
        var waits = new List<TimeSpan>();
        var api = new Api(Json(HttpStatusCode.TooManyRequests, "{}", TimeSpan.FromMinutes(10)), Json(HttpStatusCode.OK, IdsOnly));

        await Graph(api, waits).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal(new[] { TimeSpan.FromSeconds(GraphEntra.MaxWaitSeconds) }, waits);
    }

    /// <summary>A next link that comes back would be read for ever: the group fails at the first link seen again.</summary>
    [Fact]
    public async Task A_next_link_that_comes_back_fails_the_group()
    {
        var other = Members + "&$skiptoken=B";
        var api = new Api(
            Json(HttpStatusCode.OK, $$"""{"value":[],"@odata.nextLink":"{{other}}"}"""),
            Json(HttpStatusCode.OK, $$"""{"value":[],"@odata.nextLink":"{{Members}}"}"""));

        var (members, read) = await Graph(api).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal((EntraGroupRead.Failed, 0), (read, members.Count));
        Assert.Equal(2, api.Sent.Count);
    }

    /// <summary>One group's error other than throttling fails that group alone; the next groups are still read.</summary>
    [Theory]
    [InlineData(HttpStatusCode.GatewayTimeout, "{}")]
    [InlineData(HttpStatusCode.InternalServerError, """{"error":{"code":"generalException"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"Request_BadRequest"}}""")]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    [InlineData(HttpStatusCode.OK, """{"error":"no value"}""")]
    public async Task An_error_of_one_group_fails_that_group(HttpStatusCode status, string body)
    {
        var (members, read) = await Graph(new Api(Json(status, body))).MembersAsync(Group, 50_000, CancellationToken.None);

        Assert.Equal((EntraGroupRead.Failed, 0), (read, members.Count));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "refused the agent's token")]
    [InlineData(HttpStatusCode.TooManyRequests, "throttled")]
    public async Task A_refused_token_or_lasting_throttling_fails_the_task(HttpStatusCode status, string said)
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            Graph(new Api(Json(status, """{"error":{"code":"InvalidAuthenticationToken"}}"""))).MembersAsync(Group, 50_000, CancellationToken.None));

        Assert.Contains(said, ex.Message);
    }

    [Theory]
    [InlineData(1, EntraGroupRead.Truncated, 1)]
    [InlineData(2, EntraGroupRead.Whole, 2)]
    public async Task A_group_past_its_cap_is_cut_and_says_so(int max, EntraGroupRead expected, int count)
    {
        var (members, read) = await Graph(new Api(Json(HttpStatusCode.OK, IdsOnly))).MembersAsync(Group, max, CancellationToken.None);

        Assert.Equal((expected, count), (read, members.Count));
    }

    [Fact]
    public async Task A_group_id_that_is_no_guid_is_never_sent()
    {
        var api = new Api(Json(HttpStatusCode.OK, IdsOnly));

        var (_, read) = await Graph(api).MembersAsync("../users", 50_000, CancellationToken.None);

        Assert.Equal(EntraGroupRead.NotFound, read);
        Assert.Empty(api.Sent);
    }

    [Fact]
    public async Task The_tokens_roles_say_which_permissions_the_identity_has()
    {
        var both = await Graph(new Api(Json(HttpStatusCode.OK, "{}")), token: new Token("GroupMember.Read.All", "User.ReadBasic.All")).RolesAsync(CancellationToken.None);
        Assert.True(EntraGraphPermissions.ReadsMembers(both));
        Assert.True(EntraGraphPermissions.ReadsNames(both));

        var membersOnly = await Graph(new Api(Json(HttpStatusCode.OK, "{}"))).RolesAsync(CancellationToken.None);
        Assert.True(EntraGraphPermissions.ReadsMembers(membersOnly));
        Assert.False(EntraGraphPermissions.ReadsNames(membersOnly));

        var none = await Graph(new Api(Json(HttpStatusCode.OK, "{}")), token: new Token()).RolesAsync(CancellationToken.None);
        Assert.False(EntraGraphPermissions.ReadsMembers(none));
        Assert.True(EntraGraphPermissions.ReadsNames(new[] { "Directory.Read.All" }));

        // Microsoft does not promise a token's format: one that cannot be read lets Graph's own answer say.
        Assert.Null(GraphEntra.Roles("not-a-jwt"));
        Assert.True(EntraGraphPermissions.ReadsMembers(null));
    }
}
