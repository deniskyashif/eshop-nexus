using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace EShop.Orchestrator.Tools;

/// <summary>
/// A tool the orchestrator can offer to the agent. <see cref="Name"/> is unique and model-facing: MCP tools are
/// namespaced as <c>{Source}_{LocalName}</c>. The optional fields come from the tool's <c>_meta</c>:
/// <see cref="Uses"/> and <see cref="Guidance"/> for workflow tools, <see cref="Continuation"/> for workflows that can
/// pause for the user, and <see cref="UserOnly"/> for tools only the orchestrator calls, with the user's input.
/// </summary>
public sealed record ToolDescriptor(
    string Name,
    string Source,
    string LocalName,
    AIFunction Function,
    bool ReadOnly,
    bool Destructive,
    string? Guidance = null,
    string? RequiredRole = null,
    IReadOnlyList<ToolReference>? Uses = null,
    ToolContinuation? Continuation = null,
    bool UserOnly = false)
{
    public string Description => Function.Description;
}

/// <summary>An MCP tool addressed by its server (as configured) and its own name.</summary>
public sealed record ToolReference(string Server, string Tool);

/// <summary>The tools (on the same server) that continue a paused workflow run: answer a question, decide an approval, cancel.</summary>
public sealed record ToolContinuation(string Answer, string Decide, string Cancel);

/// <summary>The outcome of a tool call: the text payload, and whether the tool reported an error.</summary>
public sealed record ToolResult(bool IsError, string Text);

/// <summary>An app role a user needs on a tool source (MCP server) to use a tool.</summary>
public sealed record RolePermission(string Server, string Role);

public sealed record ToolSource(string Name, string? Instructions, ImmutableArray<ToolDescriptor> Tools);

/// <summary>
/// Connects to every configured MCP server, namespaces and describes their tools, and keeps the catalog current when a
/// server announces <c>tools/list_changed</c>. Workflows are ordinary MCP tools of the server that owns them.
/// </summary>
public sealed class ToolRegistry : IAsyncDisposable
{
    /// <summary>The <c>_meta</c> keys in which MCP servers describe their tools.</summary>
    public static class Meta
    {
        public const string RequiredRole = "eshop.nexus/requiredRole";
        public const string Uses = "eshop.nexus/uses";
        public const string Guidance = "eshop.nexus/guidance";
        public const string Continuation = "eshop.nexus/continuation";
        public const string UserOnly = "eshop.nexus/userOnly";
    }

    private readonly List<McpClient> clients = [];
    private readonly List<IAsyncDisposable> handlers = [];
    private readonly Lock gate = new();
    private ImmutableList<ToolSource> sources = [];
    private ImmutableDictionary<string, McpClientTool> rawTools = ImmutableDictionary<string, McpClientTool>.Empty;
    private readonly ILogger logger;
    private readonly Func<string, HttpMessageHandler>? handlerFactory;
    private readonly IReadOnlySet<string> trustedServers;

    private ToolRegistry(
        ILogger logger,
        IReadOnlySet<string> trustedServers,
        Func<string, HttpMessageHandler>? handlerFactory)
    {
        this.trustedServers = trustedServers;
        this.logger = logger;
        this.handlerFactory = handlerFactory;
    }

    /// <summary>Increases whenever the catalog changes, so consumers can cache derived views.</summary>
    public int Version { get; private set; }

    /// <summary>Sources (MCP servers) in configured order.</summary>
    public IReadOnlyList<ToolSource> Sources => sources;

    public IEnumerable<ToolDescriptor> Tools => sources.SelectMany(source => source.Tools);

    /// <summary>Reads the "Mcp" config section (server name → URL) and connects to each server.</summary>
    /// <param name="handlerFactory">Optional HTTP handler per server, e.g. to attach the caller's access token.</param>
    public static async Task<ToolRegistry> ConnectAsync(IConfiguration config, ILogger logger, CancellationToken cancellationToken,
        Func<string, HttpMessageHandler>? handlerFactory = null)
    {
        var registry = new ToolRegistry(
            logger,
            (config.GetSection("Tools:TrustedServers").Get<string[]>() ?? []).ToHashSet(),
            handlerFactory);
        try
        {
            foreach (var server in config.GetSection("Mcp").GetChildren())
                await registry.AddServerAsync(server.Key, new Uri(server.Value!), cancellationToken);
        }
        catch
        {
            await registry.DisposeAsync();
            throw;
        }
        return registry;
    }

    private async Task AddServerAsync(string name, Uri endpoint, CancellationToken cancellationToken)
    {
        if (name.Contains('_'))
            throw new InvalidOperationException($"MCP server name '{name}' must not contain '_'.");

        HttpClientTransportOptions options = new()
        {
            Name = name,
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp
        };
        var transport = handlerFactory is null
            ? new HttpClientTransport(options)
            : new HttpClientTransport(
                options,
                new HttpClient(handlerFactory(name)) { Timeout = Timeout.InfiniteTimeSpan },
                ownsHttpClient: true);
        var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
        clients.Add(client);

        handlers.Add(client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, async (_, ct) =>
        {
            try
            {
                await RefreshAsync(name, client, ct);
                logger.LogInformation("Refreshed tools of MCP server {Server} after tools/list_changed.", name);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not refresh tools of MCP server {Server}.", name);
            }
        }));

        await RefreshAsync(name, client, cancellationToken);
    }

    private async Task RefreshAsync(string server, McpClient client, CancellationToken cancellationToken)
    {
        var discovered = await client.ListToolsAsync(cancellationToken: cancellationToken);
        var tools = discovered.Select(tool =>
        {
            var annotations = tool.ProtocolTool.Annotations;
            // Annotations are only hints: a server we don't trust cannot exempt its tools from confirmation.
            var readOnly = trustedServers.Contains(server) && annotations?.ReadOnlyHint == true;
            var meta = tool.ProtocolTool.Meta;
            return new ToolDescriptor($"{server}_{tool.Name}", server, tool.Name, tool.WithName($"{server}_{tool.Name}"),
                readOnly, Destructive: !readOnly && (annotations?.DestructiveHint ?? true),
                Guidance: meta?[Meta.Guidance]?.GetValue<string>(),
                RequiredRole: meta?[Meta.RequiredRole]?.GetValue<string>(),
                Uses: Uses(meta?[Meta.Uses]),
                Continuation: meta?[Meta.Continuation] is JsonObject continuation
                    ? new ToolContinuation(Text(continuation, "answer"), Text(continuation, "decide"), Text(continuation, "cancel"))
                    : null,
                UserOnly: meta?[Meta.UserOnly]?.GetValue<bool>() == true);
        });
        Publish(new ToolSource(server, client.ServerInstructions, [.. tools]),
            discovered.Select(tool => KeyValuePair.Create(Key(server, tool.Name), tool)));
    }

    /// <summary>Reads <c>["Server/Tool", ...]</c>; a dependency without a server refers to a tool of an unknown server.</summary>
    private static IReadOnlyList<ToolReference>? Uses(JsonNode? uses) => uses is JsonArray array
        ? [.. array.Select(use => use?.GetValue<string>().Split('/', 2) is [var server, var tool] ? new ToolReference(server, tool)
            : new ToolReference("?", use?.ToString() ?? ""))]
        : null;

    private static string Text(JsonObject json, string name) => json[name]?.GetValue<string>() ?? "";

    private void Publish(ToolSource source, IEnumerable<KeyValuePair<string, McpClientTool>> raw)
    {
        lock (gate)
        {
            var otherNames = sources.Where(s => s.Name != source.Name).SelectMany(s => s.Tools).Select(t => t.Name).ToHashSet();
            if (source.Tools.Select(t => t.Name).FirstOrDefault(name => !otherNames.Add(name)) is { } duplicate)
                throw new InvalidOperationException($"Tool name '{duplicate}' is registered more than once.");

            rawTools = rawTools.RemoveRange(rawTools.Keys.Where(key => key.StartsWith(source.Name + "\0", StringComparison.Ordinal)))
                .AddRange(raw);
            var index = sources.FindIndex(s => s.Name == source.Name);
            sources = index < 0 ? sources.Add(source) : sources.SetItem(index, source);
            Version++;
        }
    }

    /// <summary>
    /// Calls <paramref name="tool"/> on <paramref name="server"/> directly, e.g. a workflow continuation with the user's answer.
    /// Tool errors, transport failures and unknown tools are returned as <see cref="ToolResult.IsError"/>; only cancellation throws.
    /// </summary>
    public async Task<ToolResult> CallAsync(string server, string tool, IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        if (!rawTools.TryGetValue(Key(server, tool), out var mcpTool))
            return new ToolResult(true, $"MCP tool '{tool}' on server '{server}' is not available.");

        try
        {
            var result = await mcpTool.CallAsync(arguments, cancellationToken: cancellationToken);
            var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            return new ToolResult(result.IsError == true, text);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new ToolResult(true, error.Message);
        }
    }

    /// <summary>
    /// The roles a user needs to use <paramref name="tool"/>: the role it declares, plus the roles of every tool on other
    /// servers that it uses. A dependency that is not currently registered yields a role nobody has.
    /// </summary>
    public IEnumerable<RolePermission> RequiredRoles(ToolDescriptor tool)
    {
        IEnumerable<RolePermission> own = tool.RequiredRole is { } role ? [new RolePermission(tool.Source, role)] : [];
        if (tool.Uses is not { Count: > 0 } uses)
            return own;

        var byName = Tools.ToDictionary(t => (t.Source, t.LocalName));
        return own.Concat(uses.SelectMany(use => byName.TryGetValue((use.Server, use.Tool), out var used)
            ? (used.RequiredRole is { } usedRole ? [new RolePermission(used.Source, usedRole)] : [])
            : new[] { new RolePermission(use.Server, $"{use.Tool} (unavailable)") })).Distinct();
    }

    private static string Key(string server, string tool) => $"{server}\0{tool}";

    public async ValueTask DisposeAsync()
    {
        foreach (var handler in handlers)
            await handler.DisposeAsync();
        foreach (var client in clients)
            await client.DisposeAsync();
        handlers.Clear();
        clients.Clear();
    }
}
