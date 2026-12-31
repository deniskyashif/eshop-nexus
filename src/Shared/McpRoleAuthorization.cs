using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EShop.Nexus;

/// <summary>
/// Role-based authorization for MCP tools. Each tool declares the app role it needs with
/// <c>[McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Cancel")]</c>; the role is published in the tool's
/// <c>_meta</c> (so clients can hide tools a user cannot use) and enforced here on every <c>tools/call</c>.
/// </summary>
internal static class McpRoleAuthorization
{
    public const string RequiredRole = "eshop.nexus/requiredRole";

    /// <summary>Prefix of the error text returned when a caller lacks a role; clients detect it.</summary>
    public const string ForbiddenPrefix = "Forbidden:";

    /// <summary>
    /// Enables authentication and role checks when <see cref="AuthSettings.Enabled"/>. Sessions are stateless then,
    /// because the orchestrator calls on behalf of different users and every request carries its own token.
    /// </summary>
    public static AuthSettings AddEShopAuth(this WebApplicationBuilder builder, IMcpServerBuilder mcp)
    {
        var settings = AuthSettings.Load(builder);
        if (!settings.Enabled)
        {
            mcp.WithHttpTransport();
            return settings;
        }

        builder.Services.AddEShopJwtBearer(settings);
        mcp.WithHttpTransport(options => options.Stateless = true)
            .WithRequestFilters(filters => filters
            // Only the orchestrator's own identity holds this role; users never list a server's tools.
            .AddListToolsFilter(next => async (context, cancellationToken) =>
                context.User?.IsInRole(EShopAuth.ToolsDiscoverRole) == true
                    ? await next(context, cancellationToken)
                    : throw new McpException(
                        $"{ForbiddenPrefix} listing tools requires the '{EShopAuth.ToolsDiscoverRole}' role."))
            .AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var tool = context.MatchedPrimitive as McpServerTool;
                var role = tool?.ProtocolTool.Meta?[RequiredRole]?.GetValue<string>();
                var user = context.User;
                if (role is not null && user?.IsInRole(role) != true)
                {
                    var who = user?.Identity?.IsAuthenticated == true ? user.DisplayName() : "The caller";
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock
                        {
                            Text = $"{ForbiddenPrefix} {who} does not have the '{role}' role required for {context.Params?.Name}."
                        }]
                    };
                }
                return await next(context, cancellationToken);
            }));
        return settings;
    }

    /// <summary>Maps the MCP endpoint, requiring an authenticated caller when auth is enabled.</summary>
    public static void MapEShopMcp(this WebApplication app, AuthSettings settings, string pattern = "/mcp")
    {
        var endpoint = app.MapMcp(pattern);
        if (settings.Enabled)
            endpoint.RequireAuthorization();
    }
}
