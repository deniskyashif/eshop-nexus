# eShop.Nexus

An AI agent coordinating four .NET 10 services (Inventory, Orders, Customer, Fulfillment) over MCP. Each service also
exposes REST endpoints. State and outbox records live in PostgreSQL; RabbitMQ carries NServiceBus messages and
Fulfillment runs as a durable saga. An Angular workbench talks to the orchestrator. Aspire runs PostgreSQL and
RabbitMQ in Docker and everything else from source.
See [durable fulfillment](../doc/walkthroughs/durable-fulfillment.md) for the scenario and model-free tests.

## Run

Install the [prerequisites](../README.md#prerequisites): the .NET 10 SDK, Node.js, Docker and, for the default local
model, Ollama. With Docker and Ollama running, start from the repository root:

```sh
ollama pull qwen3:1.7b    # once
dotnet run --project src/EShop.AppHost
```

The UI is at **http://localhost:4200**. Aspire builds and runs the services from source, installs the workbench's npm
packages and serves it with live reload. PostgreSQL and RabbitMQ run in containers without a persistent data volume;
when Aspire stops, the next run starts with fresh database seed data and broker state. Chat sessions persist in
PostgreSQL only for the lifetime of that run.

| Setting | Purpose |
|---|---|
| `Demo__Auth` | `Development` (default), `None` or `Entra` |
| `Demo__NoUi=true` | Skip the Angular app |
| `Demo__HoldSeconds` | How long a warehouse-change offer waits for a decision |
| `Llm__Backend` | `Ollama` (default), `OpenAI` or `Azure` |

## Configuration

The AppHost assigns fixed ports (workbench 4200, orchestrator 5100, inventory 5101, orders 5102, customer 5103,
fulfillment 5104) and passes
the MCP URLs to the orchestrator as `Mcp__{Server}`.

`Llm:Backend` selects the model backend. The orchestrator reads the settings below from its `appsettings.json` and user
secrets, with AppHost environment variables taking precedence.
Azure uses the Responses API with `low` reasoning effort and no server-side response storage, so the
deployment must be a reasoning model. Ollama uses Chat Completions.

| Backend | Settings | Connection |
|---|---|---|
| `Ollama` | `Llm:Ollama:Endpoint`, `Model` | OpenAI-compatible endpoint, dummy credential; defaults to `http://localhost:11434/v1` and `qwen3:1.7b` |
| `OpenAI` | `Llm:OpenAI:Model`, `ApiKey`, `Endpoint` | OpenAI itself, or a compatible server when `Endpoint` is set (the key is then optional) |
| `Azure` | `Llm:Azure:Endpoint`, `ApiKey`, `Deployment` | Resource URL; the client appends `/openai/v1/` |

Tool handling is configured in `EShop.Orchestrator/appsettings.json` (see [ARCHITECTURE.md](../doc/ARCHITECTURE.md#generic-orchestrator)):

| Setting | Purpose |
|---|---|
| `Tools:Approval` | `Mutating` (default): require review for tools not annotated read-only |
| `Tools:Policies:{Tool}` | Per-tool `Visible` / `RequiresApproval` overrides, using namespaced names like `Orders_CancelOrder` |
| `Tools:Selection:Mode` | `All` (every visible tool each turn) or `Search` (relevant tools only) |
| `Tools:Selection:MaxTools` | Upper bound for Search mode (playbook tools can exceed it) |
| `Agent:Playbooks` | Directory of Markdown playbooks |

Standard .NET environment overrides work, e.g. `Llm__Backend=Azure`, `Llm__Ollama__Model=...` or
`Tools__Selection__Mode=Search`; set them in the AppHost environment or its `WithEnvironment` calls.

## Authentication and authorization

The AppHost defaults to local **Development** auth, with demo users and roles. Set `Demo__Auth` to `None` or `Entra`
for the other modes; the same value is used by every service:

| `Auth:Mode` | Sign-in | Tokens to the MCP servers |
|---|---|---|
| `None` | none | none |
| `Development` | pick a demo user in the UI | signed locally with a shared demo key; **not for production** |
| `Entra` | Microsoft Entra ID (MSAL in the workbench) | On-Behalf-Of tokens per server |

```sh
dotnet run --project src/EShop.AppHost               # Demo__Auth=Development: local demo users, no tenant needed
az login --tenant <tenant> --allow-no-subscriptions
./src/scripts/setup-entra.sh                         # once per tenant: apps, app roles, consent, demo users
Demo__Auth=Entra dotnet run --project src/EShop.AppHost
```

Each MCP server defines **app roles**, declares the role each tool needs (`[McpMeta("eshop.nexus/requiredRole", ...)]`),
publishes it in the tool's `_meta`, and enforces it on every call. A denied call returns an MCP error that starts with
`Forbidden:`. The orchestrator reads the user's roles from the per-server token and **hides tools the user cannot
use**. The agent is told
which actions are unavailable and why, so it refuses them with the missing role. If a server still denies a call,
the stream emits a `forbidden` event and the UI shows a 🔒 message.

| User | Inventory | Orders | Customer | Can | Cannot |
|---|---|---|---|---|---|
| **Alice Manager** (Store Manager) | Read, Reserve | Read, Create, Cancel, Fulfill, Place | Read, Write, Loyalty | everything | — |
| **Bob** (Support Agent) | Read, Reserve | Read, Cancel | Read, Write, Loyalty | investigate, replace, cancel | place or ship orders |
| **Carol** (Warehouse Clerk) | Read, Reserve | Read, Fulfill | — | confirm and ship orders | see customers, cancel, place orders |
| **Dave** (Analyst) | Read | Read | Read | every read-only question | any change |

Role values are `{System}.{Permission}`, e.g. `Orders.Cancel`. Development users and their roles are in
`EShop.Orchestrator/appsettings.json` (`Auth:Development:Users`); `setup-entra.sh` creates the same users as
`nexus-{alice,bob,carol,dave}@<tenant domain>` with the same app role assignments.

Chat sessions belong to the user who started them.

With auth on, the MCP servers run in stateless mode, because each request carries the token of whichever user the
orchestrator is acting for. The REST routes stay unauthenticated; they are for the demo and health checks.

## Try these prompts

See the [delayed desk scenario](../doc/walkthroughs/durable-fulfillment.md#run-the-scenario). Starter prompts:

- **Overview:** Show my customers, inventory and orders.
- **Investigate:** Emma's desk on ORD-8472 was damaged. What could she get before Monday?
- **Replace:** Request a replacement for ORD-8472 and award Emma 100 goodwill points.

## Learning mode

The chat can also explain how this PoC itself works: its architecture, how a chat turn flows, the MCP servers
and tools, auth and roles, the fulfillment saga, and where each part is in the code. Ask in plain language,
type `/explain`, or use the "Learn how this PoC works" chips. For example:

- How does this PoC work? Give me a guided tour.
- Which MCP servers are connected and what tools do they expose?
- Why can't I cancel orders? / What roles does Orders_CancelOrder need?
- How does the orchestrator choose which tools to offer? Where is that implemented?

The orchestrator answers with seven read-only `Guide_*` tools (`EShop.Orchestrator/Guide/`). They run inside
the orchestrator rather than on an MCP server, and every signed-in user can use them without a role:

| Tool | Answers from |
|---|---|
| `Guide_ListTopics`, `Guide_ReadTopic`, `Guide_SearchDocs` | `doc/ARCHITECTURE.md` and the walkthroughs in `doc/walkthroughs/`, copied to `Guide/docs` at build time |
| `Guide_DescribeSystem`, `Guide_DescribeTool` | The live tool catalog: servers, instructions, annotations, `_meta`, roles and approval policy |
| `Guide_ExplainMyAccess` | The signed-in user's roles per server, and the roles they are missing |
| `Guide_FindCode` | A curated map from concepts to files and symbols (`Guide/CodeMap.cs`) |

The Guide tools are offered only when a request looks like a question about the system itself (keyword check
in `GuideTools.IsLearningRequest`), so business requests are not affected. Turn them off with
`Guide:Enabled=false`.

## APIs

Each service exposes its tools at `/mcp` and the matching REST routes below.

| Service | Routes | Tools |
|---|---|---|
| Inventory :5101 | `GET /stock`, `GET /stock/{sku}/{warehouseId}` | `ListInventory`, `GetStockLevel`, `FindAlternatives` |
| Orders :5102 | `GET /orders`, `GET /orders/{id}`, `POST /orders`, `POST /orders/{id}/replacement`, `/cancel`, `/dispatch` | `ListOrders`, `GetOrderDetails`, `PlaceOrder`, `RequestReplacement`, `CancelOrder`, `ShipOrder` |
| Customer :5103 | `GET /customers`, `GET /customers/{id}`, `POST /customers`, `POST /customers/{id}/loyalty`, `/interactions` | `ListCustomers`, `GetCustomerProfile`, `CreateCustomer`, `AwardGoodwillPoints`, `LogInteraction` |
| Fulfillment :5104 | `GET /status/{orderId}`, `GET /pending-approvals`, `POST /shipping-offers/{offerId}/approve`, `/decline` | `GetStatus`, `GetDeliveryOptions`, `ListPendingApprovals` |

The orchestrator at :5100 exposes:
- `GET /api/auth/config` (anonymous) → `{ mode, ... }`: how clients sign in (demo users, or the Entra client ID, authority and scope).
- `POST /api/auth/dev-token` (anonymous, Development mode only) → `{ token, name, roles }` for `{"user":"bob"}`.
- `GET /api/info` → `{ backend, auth, user, roles, servers }`, tool names grouped by service;
  with auth on, only the tools the signed-in user may use.
- `POST /api/chat` → `{ sessionId, reply }`, useful for manual testing.
- `POST /api/chat/stream` → NDJSON `session`, `progress`, `approval`, `input`, `forbidden`, `reply` or `error` events.
- `GET /api/work` → Fulfillment's current pending approvals on behalf of the signed-in user.
- `POST /api/work/{offerId}/{approved}` → approve or decline a business offer through Fulfillment's HTTP API.
- `DELETE /api/sessions/{id}` → discard the conversation.

With auth on, every route except the two `auth` routes needs `Authorization: Bearer <token>`.

Both chat routes accept `{"prompt":"Hi","sessionId":null,"investigationOnly":false}`. Reuse the returned
session ID for follow-ups. Session history and pending interaction state are stored in the orchestrator PostgreSQL
schema and survive an agent restart; owner checks prevent cross-user access. Aspire uses a database container without
a persistent volume, so all sessions are deleted when the AppHost stops. Missing IDs return 404; empty prompts return 400.

See [doc/](../doc/README.md) for the architecture and walkthroughs.
