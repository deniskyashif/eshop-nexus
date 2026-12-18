# Architecture

> **Aspire profile:** [Durable fulfillment](walkthroughs/durable-fulfillment.md) describes the four-context
> architecture, including the NServiceBus saga, manager inbox and agent skills. The design below describes
> the original three-service profile without a database connection.

This demo shows three API flavors: REST for direct service calls, MCP for tool discovery/invocation, and a chat API for natural-language requests.

```mermaid
flowchart TD
    Client["Chat client<br/>(UI or console)"]
    IdP["Entra ID / dev issuer<br/>(optional)"]
    Model["LLM<br/>Ollama · Azure OpenAI"]

    subgraph Orch[Orchestrator :5100]
        Agent[Agent] -->|tool calls| Registry[Tool registry]
        Registry -.-> Tokens["Token provider<br/>(McpAuthHandler)"]
    end

    subgraph Services[MCP servers]
        direction LR
        Inventory[Inventory :5101]
        Orders[Orders :5102]
        Customer[Customer :5103]
        Fulfillment[Fulfillment :5104]
    end

    Client -->|chat + Bearer<br/>NDJSON stream| Agent
    Client -.->|sign in| IdP
    Agent <-->|OpenAI API| Model
    Tokens -.->|OBO token per server| IdP
    Registry -->|MCP Streamable HTTP<br/>+ user token| Services
```

**Key concepts:**
- The orchestrator is **generic**: no eShop knowledge. Everything domain-specific comes from MCP servers (tool schemas, metadata, instructions) or configuration.
- MCP servers are **stateless**: each request is self-contained with the caller's token. Workflows run on the owning server, not the orchestrator.
- With auth enabled, **OBO token exchange** gives each server a token scoped to itself, and servers enforce roles on every call.
- **Workflows** are ordinary MCP tools that can pause (asking questions, waiting for approvals) before making changes. The orchestrator sees them as tools; the server controls their execution.

## Flow Overview

| Concern | Source |
|---|---|
| **Tools** | MCP servers in `Mcp` config; namespaced `{Server}_{Tool}` to prevent collisions |
| **Tool metadata** | Each tool's `_meta` object: required roles, dependencies, guidance, continuation tools |
| **System guidance** | MCP server instructions sent during handshake (domain knowledge, rules) |
| **Playbooks** | Markdown procedure guides in `EShop.Orchestrator/Playbooks/` |
| **Tool visibility** | `ToolPolicy` gates which tools the model sees (based on user roles, approval requirements) |
| **Tool selection** | `All` (every visible tool) or `Search` (top ~12 tools ranked by keyword relevance) |
| **Approvals** | Configured per-tool or by policy (Declared / Destructive / Mutating) |

```mermaid
flowchart LR
    Turn["User turn"] --> CP[ToolContextProvider]
    CP --> Sel[ToolSelector]
    Sel --> Tools["Selected tools<br/>(~5-12)"]
    Sel --> Guidance["Permissions<br/>+ Server guidance<br/>+ Playbooks"]
    Tools --> Agent["Agent +<br/>LLM"]
    Guidance --> Agent
    Agent --> Tools
```

## Walkthroughs

- **[Chat Session](./walkthroughs/chat-session.md)** — Complete walkthrough: session setup, tool selection, agent reasoning, MCP execution, pause points
- **[Authentication & Authorization](./walkthroughs/auth.md)** — Token exchange (OBO), role checking, Entra vs Development modes
- **[Durable Fulfillment](./walkthroughs/durable-fulfillment.md)** — The Aspire setup, the delayed-desk scenario and the fulfillment saga

## Code Layout

Paths are relative to `src/`.

| Location | Responsibility |
|---|---|
| `EShop.Inventory/`, `EShop.Orders/`, `EShop.Customer/`, `EShop.Fulfillment/` | `Program.cs` for REST/MCP hosting, an EF Core `DbContext` per service schema, and attributed tool classes (`Availability`, `OrdersApi`, `CustomerApi`, `FulfillmentApi`) |
| `EShop.AppHost/` | Aspire host: PostgreSQL, the services, the agent and the chat UI |
| `Shared/DomainError.cs` | Validation and domain errors deriving from `McpException`; REST middleware maps them to HTTP Problem Details |
| `EShop.Orchestrator/Program.cs` | Reads config, sets up auth, creates the model client, builds the tool registry, holds sessions, exposes auth/chat/info endpoints |
| `EShop.Orchestrator/LlmSetup.cs` | Builds the OpenAI client for Ollama or Azure OpenAI and adapts it to `IChatClient` |
| `EShop.Orchestrator/NexusAgent.cs` | Generic system instructions and chat options; builds the shared Microsoft Agent Framework `ChatClientAgent` with the tool context provider |
| `EShop.Orchestrator/Tools/` | Generic tool runtime: `ToolRegistry` (MCP connections, namespacing, `tools/list_changed`, workflow `_meta`), `ToolPolicy` (visibility/approval), `ToolSelector` (All/Search), `Playbook`, `ToolContextProvider` (per-turn tools + guidance) |
| `EShop.Orchestrator/Playbooks/` | Cross-system procedures in Markdown (overview) |
| `EShop.Orchestrator/SessionStore.cs` | In-memory map of session ID → MAF `AgentSession` plus a per-session request gate |
| `EShop.Orchestrator/ChatEndpoints.cs` | Chat/info endpoints; maps MAF streaming updates to NDJSON progress/approval/input/forbidden events; turns approval decisions into agent input and resumes paused workflows by calling their continuation tools with the user's answers and approval |
| `EShop.Orchestrator/Auth/` | `AuthSetup` (modes, sign-in endpoints), `DownstreamTokens` (development and Entra OBO token providers, `McpAuthHandler`), `ToolAccess` (the user's roles per server) |
| `Shared/EShopAuth.cs`, `Shared/McpRoleAuthorization.cs` | Auth settings and JWT validation shared by all services; per-tool role enforcement on the MCP servers |
| `scripts/setup-entra.sh` | Creates the Entra ID app registrations, app roles, consent and demo users, and writes `appsettings.Auth.json` |
| `chat-client/src/app/` | Angular chat component, sign-in (`AuthService`, MSAL in Entra mode) and HTTP/streaming service |
| `tests/fulfillment.mjs` | Model-free REST checks of the fulfillment saga against a running AppHost |

## Shared REST/MCP State

REST and MCP both call the same scoped service class (for example `OrdersApi`); MCP does not call the REST endpoint
internally. State is in PostgreSQL, one schema per service. Messaging endpoints use the NServiceBus outbox, so state
changes and published messages commit together.

## LLM & MCP Config

Both LLM backends use one OpenAI client: Ollama supplies its compatible endpoint and a dummy credential; Azure supplies its resource URL, `/openai/v1/`, API key, and deployment name. LLM/MCP config comes from `appsettings.json` with standard .NET overrides. Listener URLs come from each web app's `Urls` setting in `appsettings.json`. `/api/info` exposes the selected backend and tools grouped by server.

---

See [src/README.md](../src/README.md) for setup, configuration, routes, and example prompts. See the
[walkthroughs](./walkthroughs/) for the current chat, authentication and workflow designs.
