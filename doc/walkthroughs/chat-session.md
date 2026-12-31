# Chat Session

Complete walkthrough of what happens from when a user sends their first message until they see a response.

**Key insight:** The orchestrator is stateless and generic. All domain knowledge comes from the MCP servers themselves (via tool descriptions, metadata, and server instructions), from user tokens (roles), and from configuration (tool selection policies, playbooks).

## Architecture Overview

```mermaid
sequenceDiagram
    participant User as Chat Client
    participant Orch as Orchestrator<br/>(Agent + Registry)
    participant MCP as MCP Servers<br/>(Inventory, Orders, Customer)
    participant IdP as Entra ID / Dev Issuer
    participant Model as LLM

    User->>Orch: POST /api/chat<br/>(prompt, sessionId)
    activate Orch
    Note over Orch: Resolve or create session
    Orch->>IdP: Get user token per server
    activate IdP
    IdP-->>Orch: Token (with roles)
    deactivate IdP
    
    Orch->>Orch: Select ~5-12 relevant tools<br/>(ranked by keyword match)
    Orch->>Model: Chat with selected tools +<br/>permissions guidance
    activate Model
    Model->>Orch: Tool call: Orders_ListOrders
    deactivate Model
    
    Orch->>MCP: tools/call Orders_ListOrders<br/>(Bearer: user token)
    activate MCP
    MCP->>MCP: Role check: user.IsInRole("Orders.Read")
    MCP-->>Orch: [Order{id}, Order{id}, ...]
    deactivate MCP
    
    Orch->>Model: Tool result + history
    activate Model
    Model-->>Orch: Final text
    deactivate Model
    
    Orch-->>User: AskReply (reply text,<br/>any pending approvals/inputs)
    deactivate Orch
```

## Phase 1: Startup (Once)

**File:** `Program.cs`

```csharp
// 1. Setup authentication & token providers
var auth = builder.AddOrchestratorAuth();
// Reads Auth:Mode (None/Development/Entra)
// Sets up services for token acquisition

// 2. Setup LLM
var (chatClient, llmName) = LlmSetup.Create(config);

// 3. Discover tools from all MCP servers
await using var registry = await ToolRegistry.ConnectAsync(
    config,                              // Mcp section (server→URL)
    app.Logger,
    startupTimeout.Token,
    AuthSetup.McpHandlers(app.Services) // Inject auth tokens
);
// → For each server:
//   - Open MCP Streamable HTTP connection
//   - Call tools/list
//   - Extract tool metadata (_meta object)
//   - Register listener for tools/list_changed

// 4. Create shared agent instance
var agent = NexusAgent.Create(
    chatClient,
    config,
    registry,
    loggerFactory,
    access  // Tool access provider (checks user roles)
);
// Wires ToolContextProvider to select tools per turn

// 5. Create session store
var sessions = new SessionStore(agent, registry);
```

**Result:** Orchestrator ready to handle chat sessions. One agent instance shared across all sessions; each session has its own `AgentSession` (MAF conversation history).

---

## Phase 2: User Initiates Chat

**File:** `ChatEndpoints.cs` → `ResolveSession()` filter

**Request:**
```json
{
  "prompt": "Can I see my orders?",
  "sessionId": null
}
```

**What happens:**

```csharp
// 1. Validate request
if (string.IsNullOrWhiteSpace(prompt) && approval is null && input is null)
    return BadRequest("Prompt, approval decision, or input answer required");

// 2. Create or retrieve session
ChatSession session;
if (string.IsNullOrWhiteSpace(sessionId))
{
    // New session
    session = await sessions.CreateAsync(owner: user.UserId(), ct);
    // Creates:
    // - ChatSession with unique GUID
    // - Empty AgentSession (MAF history)
    // - PendingApprovals, PendingInputs collections
}
else if (!sessions.TryGet(sessionId, user.UserId(), out session))
{
    return NotFound("Unknown session");
}
// Only the session owner can use it; prevents cross-user access

// 3. Store in request context
context.HttpContext.Items[SessionItemKey] = session;
```

**Session object:** See `SessionStore.cs`

```csharp
public sealed class ChatSession(string id, AgentSession agentSession, string? owner = null)
{
    public string Id { get; }
    public AgentSession AgentSession { get; }  // MAF conversation history
    public string? Owner { get; }              // User ID (null if auth off)
    
    public Dictionary<string, ToolApprovalRequestContent> PendingApprovals { get; }
    public Dictionary<string, PendingWorkflowInput> PendingInputs { get; }
    public Dictionary<string, PendingWorkflowApproval> PendingWorkflowApprovals { get; }
    
    public async Task<T> RunExclusiveAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        // Serializes access: only one request at a time
        // Required because MAF sessions are not thread-safe
        // Timeout: NexusAgent.RequestTimeout (5 minutes)
    }
}
```

---

## Phase 3: Turn Preparation

**File:** `ChatEndpoints.cs` → `PrepareTurnAsync()`

```csharp
var turn = new ChatTurn
{
    Error = null,
    Reply = "...",
    Progress = new List<string>(),
    AgentInput = null,
    Approvals = new List<ApprovalRequest>(),
    Inputs = new List<InputRequest>()
};

// 1. Acquire exclusive session lock (serializes concurrent requests)
await session.RunExclusiveAsync(async ct => { ... }, cancellationToken);

// 2. Resolve any pending approvals or inputs from previous turns
if (request.Approval is { RequestId, Approved } decision)
{
    // User approved/rejected a tool call → remove from PendingApprovals
    // Approval tool will be called or skipped based on decision
}

if (request.Input is { RequestId, Value } answer)
{
    // User answered a workflow question → remove from PendingInputs
    // Workflow will be resumed with answer
}

// 3. Get user's tool access (role permissions)
var userAccess = await accessProvider.GetAsync(cancellationToken);
// Returns ToolAccess with:
// - UserName (display name)
// - Roles: Dict<ServerName, HashSet<RoleName>>
//   e.g., { "Orders" → {"Read", "Create"}, "Inventory" → {"Read"} }
// See ToolAccessProvider in Auth/ToolAccess.cs

// 4. Add user's message to conversation history
messages.Add(new ChatMessage(ChatRole.User, request.Prompt));

// 5. Build agent input
turn.AgentInput = new ChatCompletionOptions
{
    Messages = messages,
    Tools = ...  // Selected by ToolContextProvider (see Phase 4)
};
```

---

## Phase 4: Tool Selection

**File:** `Tools/ToolContextProvider.cs`

Runs automatically before each agent turn via `AIContextProvider.ProvideAIContextAsync()`.

```csharp
protected override async ValueTask<AIContext> ProvideAIContextAsync(
    InvokingContext context, CancellationToken cancellationToken)
{
    // 1. Get user's access (roles per server)
    var access = await accessProvider.GetAsync(cancellationToken);
    // In Entra mode: calls GetUserTokenAsync per server, extracts roles from token
    // In Development mode: uses roles from dev user config
    // See: Auth/ToolAccess.cs

    // 2. Extract keywords from user's latest message
    var messages = context.AIContext.Messages ?? [];
    var query = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
    // Example: "show my orders" → terms: {show, orders}

    // 3. Select tools via ToolSelector
    var selection = selector.Select(
        query,                                    // User's message
        RecentToolCalls(messages),               // Tools already called (keep available)
        tool => access.Allows(tool, registry)    // User can access
    );
    // → ToolSelector.Select() does:
    //   a. Filter to visible tools (via ToolPolicy)
    //   b. Filter to allowed tools (user's roles)
    //   c. If Selection.Mode == All: return all visible tools
    //   d. If Selection.Mode == Search:
    //      - Tokenize query: "show" + "orders"
    //      - Score each tool by keyword overlap
    //      - Load playbooks matching keywords
    //      - Keep forced tools (pinned, always-include, in-playbooks)
    //      - Rank by score, interleave per server
    //      - Return top MaxTools (default 12)

    // 4. Filter out blocked playbooks
    // A playbook that needs a tool user can't access is removed
    var blockedPlaybooks = selection.Playbooks
        .Where(p => p.Body.Contains(deniedTool.Name))
        .ToList();
    selection = selection with
    {
        Playbooks = [.. selection.Playbooks.Except(blockedPlaybooks)]
    };

    // 5. Generate AIContext for agent
    var denied = DeniedTools(access);
    // List of tools user cannot use → agent will refuse clearly

    return new AIContext
    {
        // Only ~5-12 most relevant tools offered
        Tools = [.. selection.Tools.Select(tool => tools[tool.Name])],
        
        // Permissions guidance + tool guidance + playbook instructions
        Instructions = PermissionGuidance(access, denied, blockedPlaybooks) 
                     + Guidance(selection)
    };
}

private static string PermissionGuidance(ToolAccess access, 
    List<(ToolDescriptor Tool, IReadOnlyList<RolePermission> Missing)> denied,
    List<(Playbook Playbook, List<string> Missing)> blockedPlaybooks)
{
    // Generates guidance like:
    // "## Permissions
    //  The user is alice.
    //  They are not authorized for:
    //  - Orders_CancelOrder: ... Missing: Orders.Cancel
    //  - Procedure 'PlaceOrder': ... Missing: Orders.Create, Orders.Place"
    //
    // Agent will see this and refuse clearly if user asks for denied action
}
```

**Result:** Agent sees a focused set of ~5-12 tools relevant to the request, clear permissions guidance, and domain instructions.

---

## Phase 5: Agent Reasoning & Tool Calls

**File:** `NexusAgent.cs` (the agent itself)

```csharp
// Agent instructions (partial):
var Instructions = """
    You are the eShop.Nexus agent. Use tools when the user needs them.
    Tool names are prefixed with the system that owns them (e.g., Orders_GetOrderDetails).
    Follow system guidance and playbooks when they apply.
    Emit only one tool call per response, then wait for its result.
    Act only within the user's permissions. If a tool says "Forbidden:",
    tell the user they lack permission and name the missing role.
    Do not retry mutations or work around permission errors.
    """;

// Agent decides: "User wants to see orders → call Orders_ListOrders"
// Streams to LLM, gets back: FunctionCallContent(Name="Orders_ListOrders", Arguments={})
```

Agent is a MAF `ChatClientAgent` with:
- No hardcoded tools (all come from registry)
- Generic instructions (no eShop knowledge)
- Per-turn tool selection (via ToolContextProvider)
- Tool approval & workflow support (via request filters & pause detection)

---

## Phase 6: Tool Invocation

**File:** `Auth/DownstreamTokens.cs` (token attachment) + MCP servers

```csharp
// 1. Orchestrator calls tool via registry
await registry.CallAsync(
    server: "Orders",
    tool: "ListOrders",
    arguments: {},
    cancellationToken
);

// 2. McpAuthHandler attaches user's token
public sealed class McpAuthHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var user = httpContext?.User;
        
        // Get token for this server
        var token = user?.Identity?.IsAuthenticated == true
            ? await tokens.GetUserTokenAsync(user, "Orders", cancellationToken)
                // On-behalf-of: exchanges user's token for Orders-scoped token
                // Contains same roles + Orders as audience
            : await tokens.GetAppTokenAsync("Orders", cancellationToken);
                // App token for startup discovery (no user request)
        
        // Attach to request
        request.Headers.Authorization = new("Bearer", token);
        
        return await base.SendAsync(request, cancellationToken);
    }
}

// 3. MCP request reaches server
// POST /mcp
// {
//   "method": "tools/call",
//   "params": {
//     "name": "ListOrders",
//     "arguments": {}
//   }
// }
// Header: Authorization: Bearer <token with user's roles>

// 4. Server's McpRoleAuthorization filter runs
[McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Read")]
[McpServerTool(Name = "ListOrders")]
public Order[] ListOrders() => store.ListOrders();

// Filter intercepts before method runs:
public static AddCallToolFilter(next => async (context, ct) =>
{
    var tool = context.MatchedPrimitive as McpServerTool;
    var role = tool?.ProtocolTool.Meta?["eshop.nexus/requiredRole"]?.GetValue<string>();
    var user = context.User;
    
    if (role is not null && user?.IsInRole(role) != true)
    {
        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock
            {
                Text = $"Forbidden: {user.DisplayName()} does not have the '{role}' role."
            }]
        };
    }
    
    return await next(context, cancellationToken);
});
```

**Token flow:**

```
Entra mode:
  User token (global) → Orchestrator 
    → OnBehouldOf exchange per server → Server-specific token (user's roles)
    → Server checks token.Roles

Development mode:
  Orchestrator issues token locally with user's roles
    → Server checks token.Roles
```

---

## Phase 7: Result Handling

**File:** `ChatEndpoints.cs` → `HandleChatAsync()` / `HandleChatStreamAsync()`

```csharp
var response = await agent.RunAsync(input, session.AgentSession, ct);
var contents = response.Messages.SelectMany(m => m.Contents).ToList();

// Process tool calls and results
foreach (var content in contents)
{
    switch (content)
    {
        case FunctionCallContent call:
            calls[call.CallId] = call.Name;
            // Progress event for streaming: "→ Calling Orders_ListOrders"
            break;

        case FunctionResultContent result:
            var name = calls.GetValueOrDefault(result.CallId, "tool");

            // 1. Check for Forbidden error
            if (Forbidden(result) is { } denial)
            {
                // "Forbidden: Alice does not have 'Orders.Cancel' role"
                // Log denial, agent will refuse user
            }

            // 2. Check for other errors
            if (IsFailure(result))
            {
                // Tool returned error; agent will report it
                // Stop calling tools (no retry)
            }

            // 3. Check if tool requires approval (destructive tools)
            if (NeedsApproval(tool, result))
            {
                var approval = new ApprovalRequest
                {
                    RequestId = Guid.NewGuid().ToString(),
                    Tool = name,
                    Arguments = result.Arguments
                };
                session.PendingApprovals[approval.RequestId] = ...;
                turn.Approvals.Add(approval);
                
                // Pause: return to user asking for approval
                // Next request: AskRequest.Approval = { RequestId, Approved: true/false }
            }

            // 4. Check if workflow paused
            var pause = TrackPause(session, registry, name, result.Result);
            if (pause.Input is { } question)
            {
                // Workflow tool paused: asked user a question
                session.PendingInputs[pause.RequestId] = 
                    new PendingWorkflowInput(...);
                turn.Inputs.Add(question);
                
                // Pause: return to user asking for answer
                // Next request: AskRequest.Input = { RequestId, Value: "answer" }
            }

            if (pause.Approval is { } workflowApproval)
            {
                // Workflow needs approval before proceeding
                session.PendingWorkflowApprovals[...] = ...;
                turn.Approvals.Add(workflowApproval);
            }

            // 5. Add result to agent history
            // Agent continues reasoning with the result
            break;

        case TextContent text:
            reply.Append(text.Text);
            break;
    }
}
```

---

## Phase 8: Pause Points

Sessions can pause awaiting user input between tool calls.

### Approval Request

Tool is marked `Destructive = true` and requires approval policy is set.

**Scenario:** Agent proposes `Orders_CancelOrder(orderId="123")`

**Response to client:**
```json
{
  "type": "approval",
  "requestId": "abc-123",
  "tool": "Orders_CancelOrder",
  "arguments": {"orderId": "123"}
}
```

**User decides:** Click Approve or Reject

**Next request:**
```json
{
  "prompt": null,
  "sessionId": "xyz",
  "approval": {
    "requestId": "abc-123",
    "approved": true
  }
}
```

**Orchestrator processes:**
```csharp
if (request.Approval is { RequestId: "abc-123", Approved: true })
{
    // Call approval tool on server
    var result = await registry.CallAsync(
        server: "Orders",
        tool: "approveCall",
        arguments: new { requestId: "abc-123" },
        cancellationToken
    );
    // Server executes the original tool call
}

if (request.Approval is { Approved: false })
{
    // Decline: remove from PendingApprovals, agent continues
}
```

### Workflow Input Request

A workflow tool paused asking the user a question.

**Scenario:** `PlaceOrder_PlaceOrder` workflow paused asking about shipping

**Response to client:**
```json
{
  "type": "input",
  "requestId": "wf-789",
  "tool": "PlaceOrder_PlaceOrder",
  "field": "shippingMethod",
  "question": "What shipping method?",
  "options": ["Standard", "Express", "Overnight"],
  "error": null
}
```

**User answers:** Selects "Express"

**Next request:**
```json
{
  "prompt": null,
  "sessionId": "xyz",
  "input": {
    "requestId": "wf-789",
    "value": "Express"
  }
}
```

**Orchestrator processes:**
```csharp
if (request.Input is { RequestId: "wf-789", Value: "Express" } answer)
{
    var pending = session.PendingInputs["wf-789"];
    
    // Resume workflow with answer
    var result = await registry.CallAsync(
        server: pending.Workflow.Server,              // "Orders"
        tool: pending.Workflow.Continuation.Answer,   // "answerQuestion"
        arguments: new 
        {
            runId = "wf-789",
            [pending.Field] = answer.Value              // shippingMethod: "Express"
        },
        cancellationToken
    );
    
    // Workflow continues; may ask more questions or complete
}
```

---

## Phase 9: Final Response

After all tool calls complete and agent generates final text.

### Non-Streaming Response (`POST /api/chat`)

```csharp
return Results.Ok(new AskReply
{
    SessionId = session.Id,
    Reply = "You have 2 orders: ...",
    Approvals = null,
    Inputs = null
});
```

### Streaming Response (`POST /api/chat/stream`)

NDJSON stream, one event per line:

```
{"type":"session","sessionId":"a1b2c3d4"}
{"type":"progress","message":"Analyzing request…"}
{"type":"progress","message":"→ Calling Orders_ListOrders"}
{"type":"progress","message":"✓ Orders_ListOrders completed"}
{"type":"reply","sessionId":"a1b2c3d4","reply":"You have 2 orders..."}
```

Or with pause:

```
{"type":"session","sessionId":"a1b2c3d4"}
{"type":"progress","message":"→ Calling Orders_CancelOrder"}
{"type":"approval","requestId":"abc-123","tool":"Orders_CancelOrder","arguments":{"orderId":"123"}}
```

(Client waits for user approval, sends new request)

---

## Phase 10: Persisted Session Continuation

`SessionStore` persists a serialized MAF `AgentSession`, its owner and pending interaction state in the orchestrator's
PostgreSQL schema. A database lease serializes requests across orchestrator instances; the agent session is reloaded
under the lease before each turn and saved when the turn ends.

```text
POST /api/chat
{
  "prompt": "What about the black one?",
  "sessionId": "a1b2c3d4",
  "investigationOnly": false
}

orchestrator.chat_sessions:
  session_id, owner_id, state (agent snapshot + pending proposals), lease_id, lease_expires_at
```

The MAF session snapshot contains the prior user and assistant messages and tool results, so a follow-up can refer to
the black desk without repeating the investigation. Pending tool-confirmation proposals and paused workflow references
are stored alongside the snapshot so they can be safely resumed after an orchestrator restart.

**Session ownership:** Every database read and turn lease is scoped to the session owner. A different user receives the
same not-found behavior as an unknown session. Aspire's PostgreSQL container has no persistent volume, so sessions
survive an orchestrator restart during a run but are intentionally cleared when Aspire stops.

---

## Key Design Points

This walkthrough is also the source of truth for the current orchestrator design. The orchestrator owns tool
discovery and selection, policy, playbooks, workflow plugin loading, session lifetime and the HTTP/streaming contract.
MAF owns the agent loop, conversation session model, streaming primitives and approval content types; MEAI owns the
chat and function abstractions; MCP owns server discovery, tool calls and transport. Domain knowledge stays in MCP
servers, playbooks and workflow plugins rather than in the generic orchestrator.

| Design | Rationale |
|--------|-----------|
| **Cross-instance session lease** | MAF sessions are not thread-safe. A PostgreSQL lease serializes requests across instances; each turn has a 5-minute timeout and a six-minute lease. |
| **Stateless MCP servers** | Orchestrator calls on behalf of different users; servers don't store session state. Each request is self-contained with the caller's token. |
| **On-behalf-of (OBO) token exchange** | User's roles enforced by the actual server they'll call, not by orchestrator's cached snapshot. Servers do real authorization. |
| **Per-turn tool selection** | Only ~5-12 tools offered per turn. Ranked by keyword relevance + user permissions. Reduces hallucination, keeps context focused. |
| **Tool selection caching** | Version counter in registry invalidates cached tool lists when servers announce `tools/list_changed`. |
| **Pause points (approvals, inputs)** | Destructive/risky tools require approval before execution. Workflows can ask clarifying questions. User controls flow. |
| **No tool retries** | If a mutation fails, agent reports it faithfully. No silent retries that might lose context. Earlier successful changes remain applied. |
| **Permission guidance** | Agent sees explicit list of tools it cannot use and roles they require. Refuses clearly instead of trying workarounds. |
| **Read-only investigation** | A session mode filters tools to those marked read-only and refuses approval/input continuations that could change state. |
| **Shared agent, persisted per-session history** | One agent instance is shared, while each session snapshot is stored in PostgreSQL with its owner and pending proposals. |

---

## Code Locations

| Component | File |
|-----------|------|
| HTTP API & endpoints | `ChatEndpoints.cs` |
| Session state & locking | `SessionStore.cs` |
| Agent creation & config | `NexusAgent.cs` |
| Tool selection logic | `Tools/ToolSelector.cs` |
| Tool context provisioning | `Tools/ToolContextProvider.cs` |
| Tool discovery & invocation | `Tools/ToolRegistry.cs` |
| User role resolution | `Auth/ToolAccess.cs` |
| Token providers | `Auth/DownstreamTokens.cs` |
| Auth setup & enforcement | `Auth/AuthSetup.cs` |
| MCP server role checks | `../Shared/McpRoleAuthorization.cs` |

---

## Debugging Tips

**Session stuck/timeout:**
- Check `ChatSession.RunExclusiveAsync()` 5-minute timeout
- Look for infinite loops in tool calls (agent calling same tool repeatedly)
- Search logs for "RunExclusiveAsync exceeded timeout"

**User can't call a tool:**
- Check roles via `/api/info` endpoint (returns user's roles per server)
- Verify token contains roles claim (check decoded JWT)
- Ensure tool has `[McpMeta(McpRoleAuthorization.RequiredRole, "RoleName")]`
- Check server's role claim type matches expectations

**Tool disappears mid-session:**
- Registry version changed (`registry.Version++`)
- Workflow or playbook cache invalidated
- Server announced `tools/list_changed`

**Agent calling wrong tool:**
- Check ToolSelector scoring (keyword overlap)
- Look at Selection.Mode config (All vs Search)
- Verify tool's description and name for keyword matching

---

## See Also

- [Architecture](../ARCHITECTURE.md) — High-level system design
- [Authentication & Authorization](./auth.md) — Tokens, roles and authorization during a chat turn
- MCP Protocol: https://modelcontextprotocol.io
