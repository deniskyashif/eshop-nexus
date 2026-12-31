namespace EShop.Orchestrator.Guide;

/// <summary>Where a concept of the PoC is implemented: a repository path and the symbol to look for.</summary>
public sealed record CodePointer(
    string Area,
    string Concept,
    string File,
    string Symbol,
    string Note);

/// <summary>
/// A curated map from concepts to code, so the agent can answer "where is this implemented?" with real paths.
/// Points at symbols rather than line numbers so it stays valid while the code moves.
/// </summary>
public static class CodeMap
{
    public static readonly IReadOnlyList<CodePointer> Entries =
    [
        new("startup", "Orchestrator composition root", "src/EShop.Orchestrator/Program.cs", "top-level statements",
            "Auth, LLM client, MCP tool registry, agent, sessions and HTTP endpoints are wired here."),
        new("llm", "LLM client setup", "src/Shared/LlmSetup.cs", "LlmSetup.Create",
            "Llm:Endpoint, Model and ApiKey configure OpenAI or Azure OpenAI through the Responses API; returns an IChatClient (Microsoft.Extensions.AI)."),
        new("agent", "Agent definition and base instructions", "src/EShop.Orchestrator/NexusAgent.cs",
            "NexusAgent.Create / Instructions",
            "One shared MAF ChatClientAgent with generic rules only; tools come per turn from a context provider."),
        new("agent", "Per-turn tools and prompt", "src/EShop.Orchestrator/Tools/ToolContextProvider.cs",
            "ToolContextProvider.ProvideAIContextAsync",
            "MAF AIContextProvider: picks tools, adds Permissions, Systems, Workflows and Skills sections."),
        new("mcp", "MCP client connections and tool catalog", "src/EShop.Orchestrator/Tools/ToolRegistry.cs",
            "ToolRegistry.ConnectAsync / RefreshAsync",
            "Streamable HTTP clients per server; tools namespaced {Server}_{Tool}; _meta and annotations read."),
        new("mcp", "Tool _meta keys", "src/EShop.Orchestrator/Tools/ToolRegistry.cs", "ToolRegistry.Meta",
            "requiredRole, uses, guidance."),
        new("mcp", "Tool selection (All vs Search)", "src/EShop.Orchestrator/Tools/ToolSelector.cs",
            "ToolSelector.Select", "Keyword ranking in Search mode; pinned tools stay available across turns."),
        new("mcp", "Visibility and approval policy", "src/EShop.Orchestrator/Tools/ToolPolicy.cs",
            "ToolPolicy.IsVisible / RequiresApproval", "Tools:Approval mode plus per-tool overrides."),
        new("mcp", "Skills", "src/EShop.Orchestrator/Tools/Skill.cs", "Skill.LoadDirectory",
            "SKILL.md files in src/EShop.Orchestrator/Skills, matched by the words in their description."),
        new("mcp", "Inventory MCP server", "src/EShop.Inventory/Reservations.cs", "Availability",
            "Server instructions in src/EShop.Inventory/Program.cs."),
        new("mcp", "Orders MCP server", "src/EShop.Orders/OrderApplication.cs", "OrdersApi",
            "Server instructions in src/EShop.Orders/OrderApplication.cs."),
        new("mcp", "Customer MCP server", "src/EShop.Customer/CustomerApi.cs", "CustomerApi",
            "Server instructions in src/EShop.Customer/Program.cs."),
        new("mcp", "Elicitation (a tool asks the user)", "src/EShop.Orchestrator/Tools/Elicitation.cs",
            "Elicitation / ElicitingFunction",
            "An MCP server's question ends the turn; the tool is called again with the user's answer."),
        new("mcp", "Customer's own agent behind a tool", "src/EShop.Customer/HistoryApi.cs",
            "HistoryApi.InvestigateCustomerHistory",
            "Elicits the topic, then runs an agent with its own skill and search/read tools."),
        new("chat", "Chat HTTP API", "src/EShop.Orchestrator/ChatEndpoints.cs", "ChatEndpoints.MapChatApi",
            "/api/info, /api/chat, /api/chat/stream (NDJSON events), /api/sessions/{id}."),
        new("chat", "Streaming turn", "src/EShop.Orchestrator/ChatEndpoints.cs", "HandleChatStreamAsync",
            "Emits session, progress, approval, input, forbidden, reply and error events."),
        new("chat", "Answering an elicited question", "src/EShop.Orchestrator/ChatEndpoints.cs", "PrepareTurnAsync",
            "The user's answer repeats the tool call directly, not through the model."),
        new("chat", "Tool approvals", "src/EShop.Orchestrator/ChatEndpoints.cs", "BuildInput",
            "Turns the user's decision into ToolApprovalResponseContent for MAF."),
        new("chat", "Sessions", "src/EShop.Orchestrator/SessionStore.cs", "SessionStore / ChatSession",
            "Per-user conversation history (MAF AgentSession), pending confirmations and questions."),
        new("auth", "Orchestrator auth setup", "src/EShop.Orchestrator/Auth/AuthSetup.cs",
            "AuthSetup.AddOrchestratorAuth / McpHandlers", "Auth:Mode None, Development or Entra."),
        new("auth", "Downstream tokens (OBO)", "src/EShop.Orchestrator/Auth/DownstreamTokens.cs",
            "EntraTokenProvider / DevelopmentTokenProvider / McpAuthHandler",
            "A token per MCP server on behalf of the user, attached to every MCP request."),
        new("auth", "What the user may do", "src/EShop.Orchestrator/Auth/ToolAccess.cs",
            "ToolAccessProvider.GetAsync / ToolAccess.MissingRoles",
            "Roles read from each server's token, i.e. exactly what that server enforces."),
        new("auth", "Role enforcement on MCP servers", "src/Shared/McpRoleAuthorization.cs",
            "McpRoleAuthorization.AddEShopAuth / MapEShopMcp",
            "JWT bearer + call-tool filter returning 'Forbidden: ...' when a role is missing."),
        new("auth", "Shared JWT settings", "src/Shared/EShopAuth.cs", "EShopAuth / AuthSettings",
            "Development users and Entra configuration."),
        new("ui", "Angular workbench", "src/chat-client/src/app/chat.service.ts", "ChatService.stream",
            "Reads the NDJSON stream; proxy.conf.js forwards /api to the orchestrator."),
        new("ui", "Slash commands and starter chips", "src/chat-client/src/app/ui.ts", "COMMANDS / STARTERS",
            "Shown only when the user has the tool they need."),
        new("guide", "This learning mode", "src/EShop.Orchestrator/Guide/GuideTools.cs", "GuideTools",
            "Orchestrator-local Guide_* tools: docs, live catalog, access explanation, code map.")
    ];

    /// <summary>Where the tools of each MCP server are defined.</summary>
    public static string? SourceFile(string server, string tool) => Entries
        .FirstOrDefault(e => e.Concept == $"{server} MCP server")
        ?.File;
}
