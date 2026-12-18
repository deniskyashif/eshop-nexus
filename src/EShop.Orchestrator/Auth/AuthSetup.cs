using EShop.Nexus;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Identity.Web;

namespace EShop.Orchestrator.Auth;

public sealed record DevSignInRequest(string User);

/// <summary>
/// Wires authentication for the selected <c>Auth:Mode</c>: incoming user tokens, downstream (MCP) tokens, and the
/// anonymous endpoints the clients use to sign in.
/// </summary>
public static class AuthSetup
{
    public static AuthSettings AddOrchestratorAuth(this WebApplicationBuilder builder)
    {
        var settings = AuthSettings.Load(builder);
        var config = builder.Configuration;
        var services = builder.Services;

        services.AddHttpContextAccessor();
        services.AddSingleton(settings);

        if (!settings.Enabled)
            return settings;

        var audiences = config.GetSection("Auth:Servers").Get<Dictionary<string, string>>() ?? [];
        if (config["Demo:Auth"] == "Development")
        {
            foreach (var server in config.GetSection("Mcp").GetChildren())
                audiences[server.Key] = "api://eshop-" + server.Key.ToLowerInvariant();
        }

        if (settings.Mode == AuthMode.Development)
        {
            services.AddEShopJwtBearer(settings);
            var tokens = new DevelopmentTokenProvider(settings, audiences);
            services.AddSingleton(tokens);
            services.AddSingleton<IDownstreamTokenProvider>(tokens);
        }
        else
        {
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddMicrosoftIdentityWebApi(config.GetSection("AzureAd"))
                .EnableTokenAcquisitionToCallDownstreamApi()
                .AddInMemoryTokenCaches();

            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                settings.ApplyEntraV2Validation(jwt.TokenValidationParameters);
                jwt.TokenValidationParameters.IssuerValidator = null;
                var failed = jwt.Events?.OnAuthenticationFailed;
                jwt.Events ??= new JwtBearerEvents();
                jwt.Events.OnAuthenticationFailed = async context =>
                {
                    await EShopAuth.LogEntraFailure(context);
                    if (failed is not null) 
                        await failed(context);
                };
            });

            services.AddAuthorization();
            services.AddSingleton<IDownstreamTokenProvider>(sp =>
                new EntraTokenProvider(sp, sp.GetRequiredService<IHttpContextAccessor>(), audiences));
        }

        return settings;
    }

    /// <summary>A handler per MCP server that attaches the caller's token, or null when auth is off.</summary>
    public static Func<string, HttpMessageHandler>? McpHandlers(IServiceProvider services)
    {
        if (services.GetService<IDownstreamTokenProvider>() is not { } tokens)
            return null;

        var http = services.GetRequiredService<IHttpContextAccessor>();
        return server => new McpAuthHandler(server, tokens, http);
    }

    /// <summary>
    /// GET /api/auth/config tells clients how to sign in. In Development mode, POST /api/auth/dev-token
    /// issues a token for one of the configured demo users.
    /// </summary>
    public static void MapAuthApi(this WebApplication app, AuthSettings settings)
    {
        var config = app.Configuration;
        app.MapGet("/api/auth/config", () => settings.Mode switch
        {
            AuthMode.Development => (object)new
            {
                mode = settings.Mode.ToString(),
                users = settings.Development.Users.Select(u => new { id = u.Key, name = u.Value.Name, roles = u.Value.Roles })
            },
            AuthMode.Entra => new
            {
                mode = settings.Mode.ToString(),
                clientId = config["AzureAd:SpaClientId"],
                authority = $"{settings.Instance.TrimEnd('/')}/{settings.TenantId}",
                scopes = new[] { config["Auth:Scope"] ?? $"api://{settings.ClientId}/Chat.Access" }
            },
            _ => new { mode = settings.Mode.ToString() }
        }).AllowAnonymous();

        if (settings.Mode == AuthMode.Development)
            app.MapPost("/api/auth/dev-token", (DevSignInRequest request, DevelopmentTokenProvider tokens) =>
                settings.Development.Users.TryGetValue(request.User, out var user)
                    ? Results.Ok(new { token = tokens.SignIn(request.User, user), name = user.Name, roles = user.Roles })
                    : Results.NotFound(new { error = $"Unknown development user '{request.User}'." }))
                .AllowAnonymous();
    }
}
