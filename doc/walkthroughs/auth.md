# Authentication & Authorization

Complete guide to how authentication and authorization work across the orchestrator and MCP servers.

## Overview

Authentication is **off by default** (`Auth:Mode=None`). Enable it with `Development` (local demo) or `Entra` (Azure AD + OBO).

```mermaid
sequenceDiagram
    participant UI as Chat UI / Console
    participant O as Orchestrator
    participant E as Entra ID<br/>(or dev issuer)
    participant S as MCP Server<br/>(Orders)
    
    UI->>E: Sign in, get token<br/>(scope: Chat.Access)
    UI->>O: POST /api/chat + Bearer token
    
    activate O
    Note over O: Extract roles from token
    Note over O: Hide tools user can't use
    O->>E: On-behalf-of exchange<br/>(for Orders server)
    activate E
    E-->>O: Token for Orders<br/>(with user's roles)
    deactivate E
    
    O->>S: tools/call Orders_GetOrderDetails<br/>+ Orders-scoped token
    activate S
    Note over S: Check: user.IsInRole("Orders.Read")
    S-->>O: Result or "Forbidden: …"
    deactivate S
    
    O-->>UI: Progress events or forbidden notice
    deactivate O
```

## Three-Layer Checks

Authorization happens at three points, each knowing different things:

### 1. Orchestrator Filters Tools (Coarse-Grained)

**When:** Before showing tools to the agent or user

**File:** `Auth/ToolAccess.cs` → `ToolAccessProvider.GetAsync()`

**What it does:**
```csharp
// Per user request, once:
var userAccess = await accessProvider.GetAsync(cancellationToken);

// Returns ToolAccess with roles per server:
// userAccess.Roles = {
//   "Orders" → {"Read", "Create"},
//   "Inventory" → {"Read", "Reserve"}
// }

// ToolSelector then filters:
var allowedTools = allTools
    .Where(tool => userAccess.Allows(tool, registry))
    .ToList();
```

**How it gets roles:**

In **Entra mode:**
```csharp
// For each MCP server, acquire a token
var token = await tokenProvider.GetUserTokenAsync(user, "Orders");
// → Uses MSAL to exchange user's token via On-Behalf-Of
// → Gets token scoped to Orders API, signed by tenant

// Extract roles from token
var roles = token.Claims
    .Where(c => c.Type == "roles")
    .Select(c => c.Value)
    .ToHashSet();  // e.g., {"Read", "Create"}
```

In **Development mode:**
```csharp
// Roles come from config (hardcoded demo users)
// src/EShop.Orchestrator/appsettings.json:
// Auth:Development:Users:alice:Roles = ["Orders.Read", "Orders.Create", ...]
```

**Role mismatch handling:**
- Tools user cannot use are **hidden** from the agent and playbooks
- Denied tools listed in permissions guidance so agent refuses clearly
- Playbooks requiring denied tools are **removed** from available procedures

### 2. Agent Decides What to Call

**When:** During LLM reasoning

**File:** `NexusAgent.cs`, `Tools/ToolContextProvider.cs`

**What the agent sees:**
```
## Permissions
The user is alice (Alice Manager).
They may use every tool offered.

OR

The user is dave (analyst).
The user is not authorized for:
- Orders_CancelOrder: Cancel a Pending order. Missing: Orders.Cancel
- Procedure "Place Order" (keywords: place, order). Missing: Orders.Create, Orders.Place
```

**Agent behavior:**
- Refuses denied actions up front (no tool call attempts)
- Does not try workarounds with other tools
- Explains missing roles clearly

### 3. MCP Server Enforces Roles (Fine-Grained)

**When:** On every `tools/call` invocation

**File:** `../Shared/McpRoleAuthorization.cs` (applies to all servers)

**What it does:**
```csharp
// Request filter runs before tool execution
if (role is not null && user?.IsInRole(role) != true)
{
    return new CallToolResult
    {
        IsError = true,
        Content = [new TextContentBlock
        {
            Text = $"Forbidden: {user.DisplayName()} does not have the '{role}' role required for {tool.Name}."
        }]
    };
}

// If authorized, tool executes
return await next(context, cancellationToken);
```

**What gets checked:**
```csharp
[McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Read")]
[McpServerTool(Name = "GetOrderDetails")]
public Order GetOrderDetails(string orderId) => store.GetOrderDetails(orderId);
```

Each tool declares its required role in `[McpMeta]`. The filter checks user's token against it.

---

## Token Exchange Flows

### Entra Mode: Multi-Hop OBO

**Goal:** Every server enforces the user's actual roles, checked against the tenant.

**Flow:**

```
User signs in
  ↓ (interactive)
  └→ Gets token for "Chat.Access" scope
     (audience = Orchestrator's app registration)

User calls /api/chat + Bearer token
  ↓
Orchestrator receives token, validates signature & audience
  ↓
Orchestrator needs to call Orders server on behalf of user
  ↓
  For "Orders" server:
    Call MSAL `GetAccessTokenForUserAsync(scopes=["api://eshop-orders/.default"])`
    ↓
    MSAL exchanges user's token via OBO flow
    ↓
    Returns token for Orders API (audience = Orders' app registration)
       with user's claims + roles in "roles" claim
  ↓
  Send to Orders: POST /mcp with Bearer: <Orders-scoped token>
  ↓
Orders server validates:
  - Signature (Entra public key)
  - Audience (must be Orders' app ID)
  - Issuer (must be tenant's v2.0 issuer)
  - Token format (must be v2)
  ↓
  Extract user's roles from "roles" claim
  ↓
  Check tool's required role: user.IsInRole("Orders.Read")
  ↓
  Execute or return 403 Forbidden
```

**Key points:**
- Each server gets a **token scoped to itself** (different audience)
- Each token carries the **user's roles** (same across all servers)
- Each server **validates the token** independently
- Workflow servers calling other servers do **another OBO** (2nd hop):
  - Orders calls Inventory as the user
  - Inventory validates Orders' OBO token, not a direct user token
  - Still enforces Inventory's roles

**Cached by MSAL:** Tokens per server per user are cached (default 5-10 min) so repeated calls to the same server don't re-exchange.

### Development Mode: Local Signing

**Goal:** Same code paths as Entra, but simpler for local testing.

**Flow:**

```
Orchestrator (dev mode) issues tokens directly:

DevelopmentTokenProvider.GetUserTokenAsync(user, "Orders")
  ↓
  Look up dev user's roles from config
  ↓
  Create JWT with:
    - iss = settings.Development.Issuer (e.g., "https://eshop-nexus.local/dev")
    - aud = server's audience from Auth:Servers (e.g., "api://eshop-orders")
    - sub = user ID
    - roles = user's roles from config
    - Signed with shared HMAC key (eshop-nexus-development-signing-key)
  ↓
  Return token
```

**MCP server receives:**
- Same JWT structure as Entra
- Different issuer and signing key
- Same role checking code (`user.IsInRole("Orders.Read")`)

**Demo users (appsettings.json):**
```json
{
  "Auth": {
    "Development": {
      "Users": {
        "alice": {
          "Name": "Alice Manager",
          "Roles": ["Orders.Read", "Orders.Create", "Orders.Cancel", ...]
        },
        "dave": {
          "Name": "Dave Analyst",
          "Roles": ["Orders.Read", "Inventory.Read", "Customer.Read"]
        }
      }
    }
  }
}
```

---

## Token Attachment to MCP Calls

**File:** `Auth/DownstreamTokens.cs` → `McpAuthHandler`

Orchestrator connects to MCP servers via HTTP. `McpAuthHandler` is a `DelegatingHandler` that wraps every request:

```csharp
public sealed class McpAuthHandler(string server, IDownstreamTokenProvider tokens, IHttpContextAccessor http)
    : DelegatingHandler(new SocketsHttpHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var user = http.HttpContext?.User;
        
        // Decide: user token or app token?
        var token = user?.Identity?.IsAuthenticated == true
            // During /api/chat: user is authenticated
            ? await tokens.GetUserTokenAsync(user, server, cancellationToken)
            // During startup (tools/list): no user context
            : await tokens.GetAppTokenAsync(server, cancellationToken);
        
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }
}
```

**Result:** Every MCP request automatically includes the right token.

---

## Role Propagation & Transitive Dependencies

**File:** `Auth/ToolAccess.cs` → `ToolAccessProvider`, `Tools/ToolRegistry.cs` → `RequiredRoles()`

Tools can declare that they use other tools. The authorization system computes **transitive role requirements**.

**Example:**

```
PlaceOrder workflow:
  - Requires role: Orders.Place
  - Uses: [Inventory_ReserveStock, Customer_GetProfile]

Inventory_ReserveStock requires: Inventory.Reserve
Customer_GetProfile requires: Customer.Read
```

**Result:** To use PlaceOrder, user must have:
- `Orders.Place` (direct)
- `Inventory.Reserve` (transitive)
- `Customer.Read` (transitive)

**How computed:**
```csharp
public IEnumerable<RolePermission> RequiredRoles(ToolDescriptor tool)
{
    // Direct role
    var own = tool.RequiredRole is { } role 
        ? [new RolePermission(tool.Source, role)] 
        : [];
    
    // Transitive: roles of all tools in Uses
    if (tool.Uses is { Count: > 0 } uses)
    {
        foreach (var dependency in uses)
        {
            var depTool = registry.Tools.FirstOrDefault(t => 
                t.Source == dependency.Server && t.LocalName == dependency.Tool);
            
            if (depTool?.RequiredRole is { } depRole)
                own.Add(new RolePermission(depTool.Source, depRole));
            else if (depTool is null)
                // Unavailable tool → add fake role nobody has
                own.Add(new RolePermission(dependency.Server, "unavailable"));
        }
    }
    
    return own;
}
```

**When used:**
- Orchestrator decides whether to offer the tool
- Playbook that names a denied dependency is removed
- Agent sees clear message: "Procedure 'Place Order' requires Orders.Create, Orders.Place"

---

## Startup Discovery (App Token)

**When:** During `Program.cs` startup, before any user session

**File:** `Program.cs`, `Auth/DownstreamTokens.cs`, `Auth/AuthSetup.cs`

```csharp
// Program.cs:
await using var registry = await ToolRegistry.ConnectAsync(
    config,
    app.Logger,
    startupTimeout.Token,
    AuthSetup.McpHandlers(app.Services)  // Handler factory
);

// AuthSetup.McpHandlers():
public static Func<string, HttpMessageHandler>? McpHandlers(IServiceProvider services)
{
    if (services.GetService<IDownstreamTokenProvider>() is not { } tokens)
        return null;

    var http = services.GetRequiredService<IHttpContextAccessor>();
    return server => new McpAuthHandler(server, tokens, http);
    // → For each MCP server, attach handler
}

// McpAuthHandler.SendAsync():
// During startup, http.HttpContext is null (not a user request)
// → Falls back to GetAppTokenAsync()

public static async Task<string> GetAppTokenAsync(string server, CancellationToken cancellationToken)
{
    // In Entra mode:
    using var scope = services.CreateScope();
    return await scope.ServiceProvider
        .GetRequiredService<ITokenAcquisition>()
        .GetAccessTokenForAppAsync(
            Scope(server),  // "api://eshop-orders/.default"
            tokenAcquisitionOptions: new TokenAcquisitionOptions 
            { 
                CancellationToken = cancellationToken 
            });
    // → Uses MSAL client credentials flow (app-to-app)
    
    // In Development mode:
    return new DevelopmentTokenProvider(...).GetAppTokenAsync(server);
    // → Locally issues token with "eshop-orchestrator" subject, no roles
}
```

**App token requirements:**
- Must have `Tools.Discover` role (app-only, not user)
- Allows calling `tools/list`, reading tool schemas and metadata
- Does NOT allow calling business tools (they require user roles)

**MCP server side:**
```csharp
// Orders server:
// On tools/list: user is app (via app token)
//   → Returns tool schemas, metadata
// On tools/call: user is app
//   → Checks tool.RequiredRole
//   → Fails (app has no user roles)
//   → Returns "Forbidden: … requires 'Orders.Read'"
```

**Result:** Startup discovers tool catalog; user operations require user tokens.

---

## Session Ownership

**File:** `SessionStore.cs`, `ChatEndpoints.cs`

Sessions are **bound to their owner** (the user who created them).

```csharp
public sealed class ChatSession(string id, AgentSession agentSession, string? owner = null)
{
    public string? Owner { get; }  // User ID
}

// Retrieve:
public bool TryGet(string id, string? owner, out ChatSession session) =>
    sessions.TryGetValue(id, out session!) && session.Owner == owner;
    // Returns only if owner matches

// Result:
// alice can only access sessions alice created
// bob cannot reuse alice's sessionId
```

**Cross-user protection:**
- Session ID alone is not enough; ownership is checked
- Each `/api/chat` request validates: `user.UserId() == session.Owner`
- Workflow paused runs also check ownership

---

## Stateless MCP Servers

**Why:** Orchestrator calls on behalf of different users; servers store no session state.

**Consequence:**
- Every MCP request is **self-contained**
- Token carries the caller's identity
- Each server validates independently
- Restarting a server doesn't lose user state (token is still valid)

**Workflow paused runs:** Stored on the Orders server, but gated by:
- Run ID (UUID)
- User ID (extracted from request's token)
- Ownership check before resuming

---

## Error Responses

### Authorization Denied

**Server response:**
```json
{
  "isError": true,
  "content": [{
    "type": "text",
    "text": "Forbidden: alice does not have the 'Orders.Cancel' role required for CancelOrder."
  }]
}
```

**Orchestrator:**
- Detects "Forbidden:" prefix
- Logs the denial
- Sends to agent as tool result
- Agent outputs: "You don't have permission to cancel orders (missing role: Orders.Cancel)"

**Client receives:**
```json
{
  "type": "forbidden",
  "tool": "Orders_CancelOrder",
  "message": "You don't have permission…"
}
```

### Invalid Token

**Server response:** HTTP 401 Unauthorized

**Orchestrator:**
- Logs authentication failure
- Returns HTTP 502 to client with generic error
- User typically needs to re-sign-in

### Entra Token Version Mismatch

**Scenario:** User's token is v1, but server expects v2

**Error:** "Token validation failed. Expected v2 token with … audience"

**Debugging:** See `EShopAuth.LogEntraFailure()` in `../Shared/EShopAuth.cs`

---

## Configuration

### Development Mode

**`appsettings.json`:**
```json
{
  "Auth": {
    "Mode": "Development",
    "Audience": "api://eshop-orchestrator",
    "Servers": {
      "Inventory": "api://eshop-inventory",
      "Orders": "api://eshop-orders",
      "Customer": "api://eshop-customer"
    },
    "Development": {
      "Issuer": "https://eshop-nexus.local/dev",
      "SigningKey": "eshop-nexus-development-signing-key-NOT-FOR-PRODUCTION",
      "Users": { /* demo users */ }
    }
  }
}
```

### Entra Mode

**`appsettings.json`:**
```json
{
  "Auth": {
    "Mode": "Entra",
    "Servers": {
      "Inventory": "api://eshop-inventory",
      "Orders": "api://eshop-orders",
      "Customer": "api://eshop-customer"
    }
  },
  "AzureAd": {
    "Instance": "https://login.microsoftonline.com/",
    "TenantId": "...",
    "ClientId": "..."
  }
}
```

**Setup:** Run `scripts/setup-entra.sh` to create app registrations, app roles, and demo users. Client secrets (`AzureAd:ClientSecret`) are stored with `dotnet user-secrets`, not in the settings files.

---

## See Also

- [Architecture](../ARCHITECTURE.md) — High-level system overview
- [Chat Session](./chat-session.md) — How authorization integrates with chat flow
- [Chat Session](./chat-session.md) — Where authorization fits into a chat turn
