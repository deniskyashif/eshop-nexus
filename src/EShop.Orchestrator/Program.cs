using EShop.Orchestrator;
using EShop.Orchestrator.Auth;
using EShop.Orchestrator.Guide;
using EShop.Orchestrator.Tools;
using EShop.Nexus;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
var config = builder.Configuration;
builder.AddDemoDefaults();

// Auth:Mode = None (default), Development (local demo users) or Entra (Entra ID + on-behalf-of).
var auth = builder.AddOrchestratorAuth();

// LLM backend (Ollama or Azure OpenAI).
var (chatClient, llmName) = LlmSetup.Create(config);
using var chatClientLifetime = chatClient;

var app = builder.Build();
app.MapHealthChecks("/health");

// Tool catalog: namespaced MCP tools from every configured server; workflows are tools of the server that owns them.
// With auth on, every MCP request carries the current user's token (or the orchestrator's own for discovery).
using var startupTimeout = new CancellationTokenSource(NexusAgent.RequestTimeout);
await using var registry = await ToolRegistry.ConnectAsync(config, app.Logger, startupTimeout.Token, AuthSetup.McpHandlers(app.Services));

var access = new ToolAccessProvider(auth, app.Services.GetService<IDownstreamTokenProvider>(),
    app.Services.GetRequiredService<IHttpContextAccessor>(), registry, app.Logger);

// Learning mode: read-only Guide_ tools that explain the PoC (docs, live catalog, access, code map). Guide:Enabled.
var guide = config.GetValue("Guide:Enabled", true)
    ? new GuideTools(
        registry,
        new ToolPolicy(config),
        config.GetSection("Tools:Selection").Get<ToolSelectionOptions>() ?? new(),
        new GuideDocs(Path.Combine(AppContext.BaseDirectory, config["Guide:Docs"] ?? "Guide/docs")),
        llmName,
        auth.Mode.ToString(),
        access)
    : null;

// One shared MAF agent; each chat session holds its own AgentSession (conversation history).
var agent = NexusAgent.Create(chatClient, config, registry, app.Services.GetRequiredService<ILoggerFactory>(), access, guide);
var sessions = new SessionStore(agent, registry);

app.MapAuthApi(auth);
if (config["Mcp:Fulfillment"] is not null)
    app.MapWorkInbox(registry, auth);
app.MapChatApi(sessions, llmName, registry, access, auth, app.Logger, guide);

await app.RunAsync();
