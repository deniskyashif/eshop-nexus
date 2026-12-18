using EShop.Nexus;
using EShop.Orchestrator.Tools;
using Microsoft.IdentityModel.JsonWebTokens;

namespace EShop.Orchestrator.Auth;

/// <summary>What the current user may do: their app roles per MCP server. Unrestricted when auth is off.</summary>
public sealed class ToolAccess
{
    public static readonly ToolAccess Unrestricted = new(null, null);

    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>>? roles;

    public ToolAccess(string? userName, IReadOnlyDictionary<string, IReadOnlySet<string>>? roles)
    {
        UserName = userName;
        this.roles = roles;
    }

    public string? UserName { get; }
    public bool IsRestricted => roles is not null;
    public IReadOnlyDictionary<string, IReadOnlySet<string>> Roles => roles ?? new Dictionary<string, IReadOnlySet<string>>();

    /// <summary>The roles the user lacks for <paramref name="tool"/>; empty when the tool may be used.</summary>
    public IReadOnlyList<RolePermission> MissingRoles(ToolDescriptor tool, ToolRegistry registry) => roles is null ? [] :
        [.. registry.RequiredRoles(tool).Where(p => !(roles.TryGetValue(p.Server, out var granted) && granted.Contains(p.Role)))];

    public bool Allows(ToolDescriptor tool, ToolRegistry registry) => MissingRoles(tool, registry).Count == 0;
}

/// <summary>
/// Resolves the <see cref="ToolAccess"/> of the user of the current HTTP request. The roles per server are read from the
/// downstream token issued for that server (OBO in Entra mode), i.e. exactly what the server itself will enforce.
/// Cached for the duration of the request.
/// </summary>
public sealed class ToolAccessProvider(AuthSettings settings, IDownstreamTokenProvider? tokens, IHttpContextAccessor http,
    ToolRegistry registry, ILogger logger)
{
    private static readonly object CacheKey = new();

    public async ValueTask<ToolAccess> GetAsync(CancellationToken cancellationToken)
    {
        if (!settings.Enabled || tokens is null)
            return ToolAccess.Unrestricted;

        var context = http.HttpContext;

        if (context?.User is not { Identity.IsAuthenticated: true } user)
            return new ToolAccess(null, new Dictionary<string, IReadOnlySet<string>>());
    
        if (context.Items[CacheKey] is ToolAccess cached)
            return cached;

        var roles = new Dictionary<string, IReadOnlySet<string>>();

        foreach (var source in registry.Sources)
        {
            try
            {
                var token = new JsonWebToken(await tokens.GetUserTokenAsync(user, source.Name, cancellationToken));
                roles[source.Name] = token.Claims.Where(c => c.Type == EShopAuth.RolesClaim).Select(c => c.Value).ToHashSet();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not acquire a token for {Server} on behalf of {User}; treating as no access.",
                    source.Name, user.DisplayName());
                roles[source.Name] = new HashSet<string>();
            }
        }

        var access = new ToolAccess(user.DisplayName(), roles);
        context.Items[CacheKey] = access;
        return access;
    }
}
