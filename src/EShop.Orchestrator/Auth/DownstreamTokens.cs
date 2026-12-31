using System.Net.Http.Headers;
using System.Security.Claims;
using EShop.Nexus;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EShop.Orchestrator.Auth;

/// <summary>Access tokens for the MCP servers: on behalf of a user, or as the orchestrator itself (tool discovery).</summary>
public interface IDownstreamTokenProvider
{
    Task<string> GetUserTokenAsync(ClaimsPrincipal user, string server, CancellationToken cancellationToken);
    Task<string> GetAppTokenAsync(string server, CancellationToken cancellationToken);
}

/// <summary>
/// Development mode: signs tokens locally with the shared development key. Sign-in tokens carry the roles configured for
/// the demo user; downstream tokens copy the caller's identity and roles with the audience of the target server.
/// </summary>
public sealed class DevelopmentTokenProvider(AuthSettings settings, IReadOnlyDictionary<string, string> serverAudiences)
    : IDownstreamTokenProvider
{
    private static readonly TimeSpan SignInLifetime = TimeSpan.FromHours(8);
    private static readonly TimeSpan DownstreamLifetime = TimeSpan.FromMinutes(10);

    public string SignIn(string userId, DevelopmentUser user) =>
        Issue(settings.Audience, userId, user.Name, user.Roles, SignInLifetime);

    public Task<string> GetUserTokenAsync(ClaimsPrincipal user, string server, CancellationToken cancellationToken) =>
        Task.FromResult(
            Issue(
                Audience(server), 
                user.UserId()!, 
                user.DisplayName(),
                user.FindAll(EShopAuth.RolesClaim)
                    .Select(c => c.Value), DownstreamLifetime));

    public Task<string> GetAppTokenAsync(string server, CancellationToken cancellationToken) =>
        Task.FromResult(
            Issue(
                Audience(server), 
                "eshop-orchestrator", 
                "eShop.Nexus orchestrator", 
                [EShopAuth.ToolsDiscoverRole],
                DownstreamLifetime, 
                app: true));

    private string Audience(string server) => serverAudiences.TryGetValue(server, out var audience)
        ? audience : throw new InvalidOperationException($"No Auth:Servers:{server} audience is configured.");

    private string Issue(string audience, string subject, string name, IEnumerable<string> roles, TimeSpan lifetime, bool app = false)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = subject, ["oid"] = subject, ["name"] = name, [EShopAuth.RolesClaim] = roles.ToArray()
        };
        if (app) claims["idtyp"] = "app";
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = settings.Development.Issuer,
            Audience = audience,
            Claims = claims,
            Expires = DateTime.UtcNow + lifetime,
            SigningCredentials = new SigningCredentials(settings.Development.Key, SecurityAlgorithms.HmacSha256)
        });
    }
}

/// <summary>
/// Entra mode: exchanges the user's token for one per MCP server with the On-Behalf-Of flow, and uses client credentials
/// for the orchestrator's own discovery calls. MSAL caches the tokens.
/// </summary>
public sealed class EntraTokenProvider(IServiceProvider services, IHttpContextAccessor http, IReadOnlyDictionary<string, string> serverAudiences)
    : IDownstreamTokenProvider
{
    public Task<string> GetUserTokenAsync(ClaimsPrincipal user, string server, CancellationToken cancellationToken)
    {
        var requestServices = http.HttpContext?.RequestServices
            ?? throw new InvalidOperationException("On-behalf-of tokens can only be acquired while handling a user request.");

        return requestServices
            .GetRequiredService<ITokenAcquisition>()
            .GetAccessTokenForUserAsync(
                [Scope(server)], 
                user: user,
                tokenAcquisitionOptions: new TokenAcquisitionOptions
                {
                    CancellationToken = cancellationToken
                });
    }

    public async Task<string> GetAppTokenAsync(string server, CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider
            .GetRequiredService<ITokenAcquisition>()
            .GetAccessTokenForAppAsync(
                Scope(server),
                tokenAcquisitionOptions: new TokenAcquisitionOptions
                {
                    CancellationToken = cancellationToken
                });
    }

    private string Scope(string server) =>
        serverAudiences.TryGetValue(server, out var audience)
            ? $"{audience.TrimEnd('/')}/.default"
            : throw new InvalidOperationException(
                $"No Auth:Servers:{server} audience is configured.");
}

/// <summary>
/// Attaches a bearer token to every MCP request: the current user's (OBO) token while handling a chat request,
/// otherwise the orchestrator's app token (startup discovery).
/// </summary>
public sealed class McpAuthHandler(string server, IDownstreamTokenProvider tokens, IHttpContextAccessor http)
    : DelegatingHandler(new SocketsHttpHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var user = http.HttpContext?.User;
        var token = user?.Identity?.IsAuthenticated == true
            ? await tokens.GetUserTokenAsync(user, server, cancellationToken)
            : await tokens.GetAppTokenAsync(server, cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }
}
