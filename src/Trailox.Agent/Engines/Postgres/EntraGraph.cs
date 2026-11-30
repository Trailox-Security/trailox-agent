using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Trailox.Agent.Runner;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>One member of a Microsoft Entra group, as Microsoft Graph gives it: '' for what it gives no value.</summary>
/// <param name="Type">
/// <c>user</c>, <c>servicePrincipal</c>, <c>group</c>, <c>device</c> or <c>orgContact</c>, from Graph's
/// <c>@odata.type</c>; <c>other</c> for any other.
/// </param>
public sealed record EntraMember(string ObjectId, string Type, string DisplayName, string Upn);

/// <summary>How the read of one group's members ended.</summary>
public enum EntraGroupRead
{
    /// <summary>Every member was read.</summary>
    Whole,

    /// <summary>The group has more members than the read keeps.</summary>
    Truncated,

    /// <summary>Graph knows no group of that object id (deleted in Microsoft Entra, while its role stays).</summary>
    NotFound,

    /// <summary>Graph refused the read (403): a group with hidden membership, or a permission the identity lacks.</summary>
    Denied,

    /// <summary>
    /// The read failed for this group alone: an error other than throttling (a 504 after its retries, a 500, a 400), no
    /// answer in time, an answer that is not a page, or a next link that leaves <c>graph.microsoft.com</c> or comes back.
    /// None of its members are given.
    /// </summary>
    Failed,
}

/// <summary>The reads the agent makes for <c>options.entra_group_members: graph</c>. A seam, so tests run without Microsoft Graph.</summary>
public interface IEntraGraph
{
    /// <summary>
    /// The application permissions (<c>roles</c>) in the agent's Microsoft Graph token; null when the token cannot be read
    /// (Microsoft does not promise its format): Graph's own answer then says.
    /// </summary>
    Task<IReadOnlyList<string>?> RolesAsync(CancellationToken ct);

    /// <summary>A group's members, nested groups' members included, up to <paramref name="max"/>.</summary>
    Task<(IReadOnlyList<EntraMember> Members, EntraGroupRead Read)> MembersAsync(string groupObjectId, int max, CancellationToken ct);
}

/// <summary>
/// The members of the Microsoft Entra groups mapped on the server, from Microsoft Graph, as the agent's own Azure identity
/// (<see cref="ArmAzureLogFiles.Credential"/>) with an application token for <c>https://graph.microsoft.com</c>:
/// <c>GET /v1.0/groups/{id}/transitiveMembers?$select=id,displayName,userPrincipalName</c>, then each
/// <c>@odata.nextLink</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>🔴 TENANT-WIDE PERMISSIONS. <c>GroupMember.Read.All</c> reads the membership of every group in the tenant, and
///   <c>User.ReadBasic.All</c> (for members' names and UPNs) every user's basic profile; neither can be narrowed to some
///   groups, and both need an administrator's consent. The agent itself reads only the groups the server maps.</item>
/// <item>With <c>GroupMember.Read.All</c> alone, Graph gives a user member its object id only (its name and UPN null),
///   and a group member its name (measured): whatever comes back is shipped, a null as ''.</item>
/// <item>A link to any other host than <c>graph.microsoft.com</c> is refused: the token goes nowhere else.</item>
/// </list>
/// </remarks>
public sealed class GraphEntra : IEntraGraph
{
    public const string Host = "graph.microsoft.com";
    public const string Scope = "https://graph.microsoft.com/.default";

    /// <summary>
    /// How often a throttled read (429, 503, 504) is sent again. Still throttled (429, 503), the task fails: the next
    /// groups would be too. A 504 fails that group alone.
    /// </summary>
    internal const int Retries = 3;

    /// <summary>The longest wait after a throttled answer, whatever its <c>Retry-After</c> says.</summary>
    internal const int MaxWaitSeconds = 60;

    /// <summary>The most members Graph gives in one page of <c>transitiveMembers</c>.</summary>
    internal const int PageSize = 999;

    private static readonly TokenRequestContext Request = new(new[] { Scope });
    private static readonly Regex Guid = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", RegexOptions.Compiled);
    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "user", "servicePrincipal", "group", "device", "orgContact" };

    private readonly HttpClient _http;
    private readonly TokenCredential _credential;
    private readonly AzureCallBudget _budget;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private AccessToken _token;

    public GraphEntra(HttpClient http, TokenCredential? credential = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _credential = credential ?? ArmAzureLogFiles.Credential();
        _budget = AzureCallBudget.For(Host);
        _delay = delay ?? Task.Delay;
    }

    public async Task<IReadOnlyList<string>?> RolesAsync(CancellationToken ct) => Roles(await TokenAsync(ct));

    public async Task<(IReadOnlyList<EntraMember> Members, EntraGroupRead Read)> MembersAsync(string groupObjectId, int max, CancellationToken ct)
    {
        if (!Guid.IsMatch(groupObjectId))
        {
            return (Array.Empty<EntraMember>(), EntraGroupRead.NotFound);
        }
        try
        {
            return await ReadAsync(groupObjectId, max, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // The HTTP client's own time ran out on this group.
            return (Array.Empty<EntraMember>(), EntraGroupRead.Failed);
        }
    }

    private async Task<(IReadOnlyList<EntraMember> Members, EntraGroupRead Read)> ReadAsync(string groupObjectId, int max, CancellationToken ct)
    {
        var members = new List<EntraMember>();
        var top = Math.Clamp(max, 1, PageSize);
        // Pages of a quarter of $top on average still reach the cap; a link that comes back is never followed.
        var maxPages = max / top * 4 + 10;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = $"https://{Host}/v1.0/groups/{groupObjectId}/transitiveMembers?$select=id,displayName,userPrincipalName&$top={top}";
        while (next != null)
        {
            if (!seen.Add(next))
            {
                return (Array.Empty<EntraMember>(), EntraGroupRead.Failed);
            }
            if (seen.Count > maxPages)
            {
                return (members, EntraGroupRead.Truncated);
            }
            using var response = await GetAsync(next, ct);
            TaskHeartbeat.Beat();
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return (Array.Empty<EntraMember>(), EntraGroupRead.NotFound);
                case HttpStatusCode.Forbidden:
                    return (Array.Empty<EntraMember>(), EntraGroupRead.Denied);
                case HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable:
                    throw Worded(response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct));
            }
            if (!response.IsSuccessStatusCode || Page(await response.Content.ReadAsByteArrayAsync(ct), members) is not { } page)
            {
                return (Array.Empty<EntraMember>(), EntraGroupRead.Failed);
            }
            next = page.Next;
            if (members.Count >= max)
            {
                var whole = members.Count == max && next == null;
                return (members.Take(max).ToList(), whole ? EntraGroupRead.Whole : EntraGroupRead.Truncated);
            }
            if (next != null && !(Uri.TryCreate(next, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps && link.Host == Host))
            {
                // 🔴 The token goes to graph.microsoft.com only.
                return (Array.Empty<EntraMember>(), EntraGroupRead.Failed);
            }
        }
        return (members, EntraGroupRead.Whole);
    }

    /// <summary>
    /// One page's members into <paramref name="members"/>, and its <c>@odata.nextLink</c> (null at the last page); null for
    /// an answer that is no page.
    /// </summary>
    internal static (string? Next, int Count)? Page(byte[] body, List<EntraMember> members)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var before = members.Count;
            foreach (var m in value.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object))
            {
                var type = Str(m, "@odata.type") is { } t && t.StartsWith("#microsoft.graph.", StringComparison.Ordinal)
                    && Types.Contains(t["#microsoft.graph.".Length..]) ? t["#microsoft.graph.".Length..] : "other";
                members.Add(new EntraMember((Str(m, "id") ?? "").ToLowerInvariant(), type, Str(m, "displayName") ?? "",
                    Str(m, "userPrincipalName") ?? ""));
            }
            return (Str(root, "@odata.nextLink"), members.Count - before);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A GET, sent again after a throttled answer (its <c>Retry-After</c>, else 10, 20, 30 s), up to <see cref="Retries"/> times.</summary>
    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await _budget.WaitAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new SourceException($"Microsoft Graph: {ex.Message}");
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                && attempt < Retries)
            {
                // A wait Graph asks for is kept within a minute: the day's catalog waits on it.
                var wait = TimeSpan.FromSeconds(Math.Min(MaxWaitSeconds,
                    (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10 * (attempt + 1))).TotalSeconds));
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
            _token = await _credential.GetTokenAsync(Request, ct);
            return _token.Token;
        }
        catch (Azure.Identity.AuthenticationFailedException ex)
        {
            throw new SourceException($"Microsoft Graph: no token for the agent's Azure identity ({Runner.EndpointSession.Trim(ex.Message)}). "
                + "Give the agent a managed identity, or a service principal in AZURE_TENANT_ID, AZURE_CLIENT_ID and AZURE_CLIENT_SECRET");
        }
    }

    /// <summary>
    /// The <c>roles</c> claim of a token (its application permissions), read without checking the signature: none when it
    /// has no such claim, null when it is not a token that can be read.
    /// </summary>
    internal static IReadOnlyList<string>? Roles(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("roles", out var roles)
                && roles.ValueKind == JsonValueKind.Array
                ? roles.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!).ToList()
                : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A failed read as what to change: Graph's error is <c>{"error": {"code": ..., "message": ...}}</c>.</summary>
    private static SourceException Worded(HttpStatusCode status, byte[] body)
    {
        var code = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                code = Str(e, "code") ?? "";
            }
        }
        catch (JsonException)
        {
        }
        return status switch
        {
            HttpStatusCode.Unauthorized => new SourceException($"Microsoft Graph refused the agent's token ({code})"),
            HttpStatusCode.TooManyRequests => new SourceException($"Microsoft Graph: throttled ({code}), {Retries + 1} times"),
            _ => new SourceException($"Microsoft Graph: group members could not be read: {(int)status} {code}".TrimEnd()),
        };
    }
}

/// <summary>The Microsoft Graph permissions that let the agent read group members, and members' names.</summary>
public static class EntraGraphPermissions
{
    /// <summary>Any of these reads a group's members. <c>GroupMember.Read.All</c> is the least.</summary>
    public static readonly string[] Members =
        { "GroupMember.Read.All", "Group.Read.All", "GroupMember.ReadWrite.All", "Group.ReadWrite.All", "Directory.Read.All", "Directory.ReadWrite.All" };

    /// <summary>Any of these gives a user member its name and UPN. <c>User.ReadBasic.All</c> is the least.</summary>
    public static readonly string[] Names =
        { "User.ReadBasic.All", "User.Read.All", "User.ReadWrite.All", "Directory.Read.All", "Directory.ReadWrite.All" };

    /// <summary>Whether the token's permissions read members; true when they could not be read (Graph's answer then says).</summary>
    public static bool ReadsMembers(IReadOnlyList<string>? roles) => roles == null || roles.Any(r => Members.Contains(r, StringComparer.Ordinal));

    public static bool ReadsNames(IReadOnlyList<string>? roles) => roles == null || roles.Any(r => Names.Contains(r, StringComparer.Ordinal));
}
