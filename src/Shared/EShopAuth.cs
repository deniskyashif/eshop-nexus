using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EShop.Nexus;

public enum AuthMode
{
    /// <summary>No authentication or authorization (default).</summary>
    None,
    /// <summary>Locally signed tokens for the demo users in <c>Auth:Development:Users</c>. Not for production.</summary>
    Development,
    /// <summary>Microsoft Entra ID tokens; the orchestrator calls the services on behalf of the user (OBO).</summary>
    Entra
}

/// <summary>
/// Authentication settings shared by the orchestrator and the MCP servers.
/// <c>Auth:Mode</c> selects the mode; Entra details come from the standard <c>AzureAd</c> section.
/// </summary>
public sealed class AuthSettings
{
    /// <summary>Optional file with tenant-specific settings, written by <c>scripts/setup-entra.sh</c>.</summary>
    public const string SettingsFile = "appsettings.Auth.json";

    public AuthMode Mode { get; init; }
    public bool Enabled => Mode != AuthMode.None;

    /// <summary>The audience of this API in Development mode. Entra mode uses v2 tokens, whose audience is <see cref="ClientId"/>.</summary>
    public string Audience { get; init; } = "";
    public string? ClientId { get; init; }
    public string? TenantId { get; init; }
    public string Instance { get; init; } = "https://login.microsoftonline.com/";
    public DevelopmentAuthSettings Development { get; init; } = new();

    public string Authority => $"{Instance.TrimEnd('/')}/{TenantId}/v2.0";

    public static AuthSettings Load(WebApplicationBuilder builder)
    {
        builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, SettingsFile), optional: true);
        var config = builder.Configuration;
        var settings = new AuthSettings
        {
            Mode = config.GetValue<AuthMode?>("Demo:Auth") ?? config.GetValue("Auth:Mode", AuthMode.None),
            Audience = config["Demo:Auth"] == "Development"
                ? config["Auth:Audience"] ?? ""
                : config["AzureAd:Audience"] ?? config["Auth:Audience"] ?? "",
            ClientId = config["AzureAd:ClientId"],
            TenantId = config["AzureAd:TenantId"],
            Instance = config["AzureAd:Instance"] ?? "https://login.microsoftonline.com/",
            Development = config.GetSection("Auth:Development").Get<DevelopmentAuthSettings>() ?? new()
        };
        if (settings.Mode == AuthMode.Entra
            && (string.IsNullOrWhiteSpace(settings.TenantId) || string.IsNullOrWhiteSpace(settings.ClientId)))
        {
            throw new InvalidOperationException(
                $"Auth:Mode=Entra requires AzureAd:TenantId and AzureAd:ClientId. Run scripts/setup-entra.sh to create {SettingsFile}.");
        }
        return settings;
    }
}

public sealed class DevelopmentAuthSettings
{
    public string Issuer { get; set; } = "https://eshop-nexus.local/dev";
    /// <summary>Shared HMAC key for locally issued tokens. Demo only: anyone with the key can mint tokens.</summary>
    public string SigningKey { get; set; } = "eshop-nexus-development-signing-key-NOT-FOR-PRODUCTION";
    public Dictionary<string, DevelopmentUser> Users { get; set; } = [];

    public SymmetricSecurityKey Key => new(Encoding.UTF8.GetBytes(SigningKey));
}

public sealed class DevelopmentUser
{
    public string Name { get; set; } = "";
    public string[] Roles { get; set; } = [];
}

public static class EShopAuth
{
    /// <summary>The claim carrying Entra app roles (and the roles of development tokens).</summary>
    public const string RolesClaim = "roles";

    /// <summary>The application role needed to list the tools of an MCP server.</summary>
    public const string ToolsDiscoverRole = "Tools.Discover";

    /// <summary>Validates bearer tokens issued for this API, by Entra or by the development issuer.</summary>
    public static void AddEShopJwtBearer(this IServiceCollection services, AuthSettings settings)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            var validation = options.TokenValidationParameters;
            validation.NameClaimType = "name";
            validation.RoleClaimType = RolesClaim;
            if (settings.Mode == AuthMode.Development)
            {
                options.RequireHttpsMetadata = false;
                validation.ValidAudience = settings.Audience;
                validation.ValidIssuer = settings.Development.Issuer;
                validation.IssuerSigningKey = settings.Development.Key;
            }
            else
            {
                options.Authority = settings.Authority;
                settings.ApplyEntraV2Validation(validation);
                options.Events = new JwtBearerEvents { OnAuthenticationFailed = EShopAuth.LogEntraFailure };
            }
        });
        services.AddAuthorization();
    }

    /// <summary>
    /// Entra mode accepts v2 access tokens only: audience = the API's client ID, issuer = the tenant's v2.0 issuer.
    /// Every app registration requests v2 tokens (<c>requestedAccessTokenVersion: 2</c>, set by setup-entra.sh).
    /// </summary>
    public static void ApplyEntraV2Validation(this AuthSettings settings, TokenValidationParameters validation)
    {
        validation.ValidAudience = settings.ClientId;
        validation.ValidAudiences = null;
        validation.ValidIssuer = $"{settings.Instance.TrimEnd('/')}/{settings.TenantId}/v2.0";
        validation.ValidIssuers = null;
    }

    /// <summary>Explains the most likely cause when a v1 token (or a token for another API) is rejected.</summary>
    public static Task LogEntraFailure(AuthenticationFailedContext context)
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("EShop.Auth");
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : "";
        var jwt = new JsonWebTokenHandler().CanReadToken(token) ? new JsonWebToken(token) : null;
        logger.LogWarning(context.Exception,
            "Token rejected: expected a v2 token with the client ID as audience. Got ver={Version}, aud={Audience}, iss={Issuer}.",
            jwt?.Claims.FirstOrDefault(c => c.Type == "ver")?.Value, string.Join(",", jwt?.Audiences ?? []), jwt?.Issuer);
        return Task.CompletedTask;
    }

    /// <summary>Stable user identifier: Entra object ID, falling back to the subject.</summary>
    public static string? UserId(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated != true ? null
            : (user.FindFirst("oid") ?? user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")
                ?? user.FindFirst("sub") ?? user.FindFirst(ClaimTypes.NameIdentifier))?.Value;

    public static string DisplayName(this ClaimsPrincipal user) =>
        (user.FindFirst("name") ?? user.FindFirst("preferred_username") ?? user.FindFirst(ClaimTypes.Name))?.Value
            ?? user.UserId() ?? "anonymous";
}
