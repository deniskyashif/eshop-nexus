# Architecture

> The [durable fulfillment walkthrough](walkthroughs/durable-fulfillment.md) describes the current four-context
> design, including RabbitMQ messaging, persisted chat sessions, the Work API and the durable fulfillment saga.

This demo shows three API flavors: REST for direct service calls, MCP for tool discovery/invocation, and a chat API for natural-language requests.

```mermaid
sequenceDiagram
    participant UI as Chat workbench
    participant IdP as Entra ID<br/>(or dev issuer)
    participant O as Orchestrator<br/>:5100
    participant M as LLM
    participant S as Orders :5102<br/>Inventory :5101<br/>Customer :5103
    participant F as Fulfillment :5104<br/>(process manager)

    UI->>IdP: Sign in

    Note over UI,F: Conversation (Chat API)
    UI->>O: Prompt + user token
    O->>M: History + selected tools
    M-->>O: Proposed tool call
    O->>IdP: On-behalf-of exchange
    IdP-->>O: Token for the target server
    O->>S: MCP tools/call (Fulfillment tools too)
    S-->>O: Result
    O->>M: Tool result
    M-->>O: Answer
    O-->>UI: NDJSON progress + reply

    Note over UI,F: Durable work (RabbitMQ, continues without the conversation)
    S-)F: Order events
    F-)S: Hold, confirm or release stock
    S-)F: Outcome
    F-)O: ShippingExpenseApprovalRequested
    O-->>UI: WorkChanged (SignalR)

    Note over UI,F: Manager decision (Work API, no LLM)
    UI->>O: GET /api/work, approve or decline
    O->>F: HTTP + delegated token
    F-->>O: Pending offers or decision accepted
    O-->>UI: Result
```

Solid arrows are requests, dashed arrows are responses or notifications, and open arrowheads are RabbitMQ messages.
The orchestrator and the services keep their state in PostgreSQL, each in its own schema.

**Key concepts:**
- The orchestrator owns conversations, persisted sessions, tool discovery and interaction—not order or fulfillment rules.
- MCP calls use delegated user identity; each context validates permissions. Tool discovery uses the orchestrator's
  own identity, the only one allowed to list tools. The Work API uses HTTP for known manager decisions.
- The agent session is serialized to PostgreSQL with its owner and pending interaction state. A database lease serializes
  turns across instances. Aspire's PostgreSQL container has no data volume, so sessions are durable within one run but
  disappear when Aspire stops.
- Orders, Inventory and Fulfillment exchange durable messages over RabbitMQ. SQL persistence and the outbox share the
  PostgreSQL database with the owning service's state.
- The agent investigates and proposes actions. Fulfillment's explicit process manager owns offers, approval rules,
  timeout handling and work that outlives the conversation.

## Flow Overview

| Concern | Source |
|---|---|
| **Tools** | MCP servers in `Mcp` config; namespaced `{Server}_{Tool}` to prevent collisions |
| **Tool metadata** | Each tool's `_meta` object: required roles, dependencies, guidance |
| **System guidance** | MCP server instructions sent during handshake (domain knowledge, rules) |
| **Skills** | Markdown procedures loaded from the orchestrator's `Skills/` directory |
| **Tool visibility** | `ToolPolicy` gates tools by user roles, interaction mode and policy |
| **Tool selection** | `All` or `Search` (relevant tools, pinned skills and recently used tools) |
| **Tool confirmation** | Mutating or unannotated tools require explicit confirmation by default; each is used once |
| **Elicitation** | A tool's question ends the turn; the user's answer repeats the call, without the model |
| **Agent behind a tool** | Customer runs its own agent for `InvestigateCustomerHistory`; transcripts stay in Customer |
| **Business approval** | Fulfillment owns approval state; the Work API submits a manager's HTTP decision |
| **Sessions** | PostgreSQL snapshots in the orchestrator schema; owner checks and a cross-instance lease |

```mermaid
sequenceDiagram
    participant A as Agent runtime
    participant CP as ToolContextProvider
    participant Sel as ToolSelector
    participant M as LLM
    participant S as MCP server

    A->>CP: Conversation + user
    CP->>Sel: User messages, recent tool calls, access filter
    Sel-->>CP: Selected tools + matching skills
    CP-->>A: Tools + permissions, server guidance, skills

    loop Until the model returns an answer
        A->>M: History + tools + instructions
        M-->>A: Tool call
        opt Mutating or unannotated tool
            Note over A: Pause until the user confirms
        end
        A->>S: tools/call
        S-->>A: Result
    end

    A->>M: History with results
    M-->>A: Final answer
```

## Walkthroughs

- **[Chat Session](./walkthroughs/chat-session.md)** — Complete walkthrough: session setup, tool selection, agent reasoning, MCP execution, pause points
- **[Authentication & Authorization](./walkthroughs/auth.md)** — Token exchange (OBO), role checking, Entra vs Development modes
- **[Durable Fulfillment](./walkthroughs/durable-fulfillment.md)** — The Aspire setup, the delayed-desk scenario and the fulfillment saga
- **[Long-running Processes](./processes/README.md)** — Swimlane diagrams of the fulfillment saga and the stock hold, linked to the code

## Code Layout

Paths are relative to `src/`.

| Location | Responsibility |
|---|---|
| `EShop.Inventory/`, `EShop.Orders/`, `EShop.Customer/`, `EShop.Fulfillment/` | `Program.cs` for REST/MCP hosting, an EF Core `DbContext` per service schema, and attributed tool classes (`Availability`, `OrdersApi`, `CustomerApi`, `FulfillmentApi`) |
| `EShop.AppHost/` | Aspire host: PostgreSQL and RabbitMQ in containers; services, orchestrator and workbench from source |
| `Shared/Endpoint.cs` | RabbitMQ transport, PostgreSQL SQL persistence and transactional outbox setup for message endpoints |
| `Shared/DomainError.cs` | Validation and domain errors deriving from `McpException`; REST middleware maps them to HTTP Problem Details |
| `EShop.Orchestrator/Program.cs` | Reads config, sets up auth, model, MCP registry, PostgreSQL sessions, RabbitMQ invalidation subscription and APIs |
| `Shared/LlmSetup.cs` | Builds the Responses API client for OpenAI or Azure OpenAI and adapts it to `IChatClient` |
| `EShop.Orchestrator/NexusAgent.cs` | Generic system instructions and chat options; builds the shared Microsoft Agent Framework `ChatClientAgent` |
| `EShop.Orchestrator/Tools/` | Tool registry, namespacing, discovery refresh, elicitation, policy, selector, skills and per-turn context provider |
| `EShop.Customer/HistoryApi.cs` | Customer's own agent behind `InvestigateCustomerHistory`, with its skill in `Skills/` |
| `EShop.Orchestrator/WorkInbox.cs` | Work API bridge to Fulfillment HTTP endpoints using the current user's delegated token |
| `EShop.Orchestrator/SessionStore.cs` | PostgreSQL session snapshots, pending interaction state and cross-instance request leases |
| `EShop.Orchestrator/ChatEndpoints.cs` | Owner-scoped chat endpoints; streams NDJSON and resumes confirmed tool proposals or answered questions |
| `EShop.Orchestrator/Auth/` | `AuthSetup` (modes, sign-in endpoints), `DownstreamTokens` (development and Entra OBO token providers, `McpAuthHandler`), `ToolAccess` (the user's roles per server) |
| `Shared/EShopAuth.cs`, `Shared/McpRoleAuthorization.cs` | Auth settings and JWT validation shared by all services; per-tool role enforcement on the MCP servers |
| `scripts/setup-entra.sh` | Creates the Entra ID app registrations, app roles, consent and demo users, and writes `appsettings.Auth.json` |
| `scripts/teardown-entra.sh` | Deletes what `setup-entra.sh` created, in Entra ID and locally |
| `chat-client/src/app/` | Angular chat component, sign-in (`AuthService`, MSAL in Entra mode) and HTTP/streaming service |
| `tests/fulfillment.mjs` | Model-free REST checks of the fulfillment saga against a running AppHost |

## Shared REST/MCP State

REST and MCP both call the same scoped service operation (for example `OrdersApi`); MCP does not call the REST endpoint
internally. State is in PostgreSQL, one schema per context plus the orchestrator's session schema. RabbitMQ carries
NServiceBus messages; SQL persistence and the outbox remain in PostgreSQL, so service state and outgoing messages commit
together. Aspire does not attach a PostgreSQL data volume.

## LLM & MCP Config

The orchestrator and Customer each use a client for OpenAI or Azure OpenAI, configured by `Llm:Endpoint`, `Llm:Model` (the deployment name on Azure) and `Llm:ApiKey`, and calls the Responses API. Aspire builds and runs the services from source. `/api/info` exposes the model and tools grouped by server.

---

See [src/README.md](../src/README.md) for setup, configuration, routes, and example prompts. See the
[walkthroughs](./walkthroughs/) for the current chat, authentication and workflow designs.
