# Architecture

> The [durable fulfillment walkthrough](walkthroughs/durable-fulfillment.md) describes the current four-context
> design, including RabbitMQ messaging, persisted chat sessions, the Work API and the durable fulfillment saga.

This demo shows three API flavors: REST for direct service calls, MCP for tool discovery/invocation, and a chat API for natural-language requests.

```mermaid
flowchart TD
    Client["Chat workbench"]
    IdP["Entra ID / development issuer"]
    Model["LLM<br/>Local Ollama · OpenAI · Azure OpenAI"]
    Postgres[("PostgreSQL<br/>sessions, service state, outbox")]
    Rabbit["RabbitMQ transport"]

    subgraph Orch[Orchestrator :5100]
        ChatAPI[Chat API + agent runtime] -->|tool calls| Registry[Tool registry]
        WorkAPI[Work API] -->|HTTP, delegated identity| Fulfillment
        ChatAPI --> Sessions["Session store<br/>owner-scoped snapshots + pending interactions"]
        ChatAPI --> Registry
    end

    subgraph Services[Bounded-context services]
        direction LR
        Inventory[Inventory :5101]
        Orders[Orders :5102]
        Customer[Customer :5103]
        Fulfillment[Fulfillment :5104<br/>process manager]
    end

    Client -->|chat, work, NDJSON stream| ChatAPI
    Client -.->|sign in| IdP
    ChatAPI <-->|OpenAI API| Model
    Registry -->|MCP Streamable HTTP + user token| Services
    Sessions --> Postgres
    Services --> Postgres
    Orders -->|outbox events| Rabbit
    Rabbit --> Fulfillment
    Rabbit -->|work invalidation| ChatAPI
    Fulfillment <-->|hold / confirm / release| Inventory
```

**Key concepts:**
- The orchestrator owns conversations, persisted sessions, tool discovery and interaction—not order or fulfillment rules.
- MCP calls use delegated user identity; each context validates permissions. The Work API uses HTTP for known manager decisions.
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
| **Tool metadata** | Each tool's `_meta` object: required roles, dependencies, guidance, continuation tools |
| **System guidance** | MCP server instructions sent during handshake (domain knowledge, rules) |
| **Skills and playbooks** | Markdown procedures loaded from the orchestrator's `Skills/` and `Playbooks/` directories |
| **Tool visibility** | `ToolPolicy` gates tools by user roles, interaction mode and policy |
| **Tool selection** | `All` or `Search` (relevant tools, pinned skills and recently used tools) |
| **Tool confirmation** | Mutating or unannotated tools require explicit confirmation by default |
| **Business approval** | Fulfillment owns approval state; the Work API submits a manager's HTTP decision |
| **Sessions** | PostgreSQL snapshots in the orchestrator schema; owner checks and a cross-instance lease |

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
| `EShop.AppHost/` | Aspire host: PostgreSQL and RabbitMQ in containers; services, orchestrator and workbench from source |
| `Shared/Endpoint.cs` | RabbitMQ transport, PostgreSQL SQL persistence and transactional outbox setup for message endpoints |
| `Shared/DomainError.cs` | Validation and domain errors deriving from `McpException`; REST middleware maps them to HTTP Problem Details |
| `EShop.Orchestrator/Program.cs` | Reads config, sets up auth, model, MCP registry, PostgreSQL sessions, RabbitMQ invalidation subscription and APIs |
| `EShop.Orchestrator/LlmSetup.cs` | Builds the OpenAI client for Ollama or Azure OpenAI and adapts it to `IChatClient` |
| `EShop.Orchestrator/NexusAgent.cs` | Generic system instructions and chat options; builds the shared Microsoft Agent Framework `ChatClientAgent` |
| `EShop.Orchestrator/Tools/` | Tool registry, namespacing, discovery refresh, policy, selector, skills and per-turn context provider |
| `EShop.Orchestrator/WorkInbox.cs` | Work API bridge to Fulfillment HTTP endpoints using the current user's delegated token |
| `EShop.Orchestrator/SessionStore.cs` | PostgreSQL session snapshots, pending interaction state and cross-instance request leases |
| `EShop.Orchestrator/ChatEndpoints.cs` | Owner-scoped chat endpoints; streams NDJSON and resumes confirmed tool proposals or paused workflows |
| `EShop.Orchestrator/Auth/` | `AuthSetup` (modes, sign-in endpoints), `DownstreamTokens` (development and Entra OBO token providers, `McpAuthHandler`), `ToolAccess` (the user's roles per server) |
| `Shared/EShopAuth.cs`, `Shared/McpRoleAuthorization.cs` | Auth settings and JWT validation shared by all services; per-tool role enforcement on the MCP servers |
| `scripts/setup-entra.sh` | Creates the Entra ID app registrations, app roles, consent and demo users, and writes `appsettings.Auth.json` |
| `chat-client/src/app/` | Angular chat component, sign-in (`AuthService`, MSAL in Entra mode) and HTTP/streaming service |
| `tests/fulfillment.mjs` | Model-free REST checks of the fulfillment saga against a running AppHost |

## Shared REST/MCP State

REST and MCP both call the same scoped service operation (for example `OrdersApi`); MCP does not call the REST endpoint
internally. State is in PostgreSQL, one schema per context plus the orchestrator's session schema. RabbitMQ carries
NServiceBus messages; SQL persistence and the outbox remain in PostgreSQL, so service state and outgoing messages commit
together. Aspire does not attach a PostgreSQL data volume.

## LLM & MCP Config

All LLM backends use one OpenAI client: Ollama, installed on the host, supplies its compatible endpoint and a dummy credential; OpenAI or a compatible server supplies its model and, if needed, an endpoint and API key; Azure supplies its resource URL, `/openai/v1/`, API key, and deployment name. Aspire builds and runs the services from source. `/api/info` exposes the selected backend and tools grouped by server.

---

See [src/README.md](../src/README.md) for setup, configuration, routes, and example prompts. See the
[walkthroughs](./walkthroughs/) for the current chat, authentication and workflow designs.
