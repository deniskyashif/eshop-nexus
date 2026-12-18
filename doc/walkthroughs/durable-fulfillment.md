# The delayed desk: a durable fulfillment demo

Bob in customer support is helping the customer Emma. Alice Manager is a different person with permission to
approve exceptional shipping costs. Only the latter can make the decision. The agent can investigate for either user.

## Start from the repository root

Install .NET 10, Node.js (compatible with Angular 22) and npm. For chat, start Ollama and run
`ollama pull qwen3:8b`. Start Docker or Podman and run:

```sh
dotnet run --project src/EShop.AppHost
```

Aspire starts one PostgreSQL container, the four ASP.NET Core services, the agent and Angular. The database is
discarded when the AppHost stops, so every run starts fresh.
Open http://localhost:4200. The console prints the Aspire dashboard URL. The demo uses fixed ports
5100–5104 and 4200; stop the standalone demo before starting it. Allow time for the first image pull,
NuGet and npm restore. NServiceBus is subject to [Particular's licensing terms](https://particular.net/pricing).

The default `Demo__Auth=Development` uses local demo personas. `Demo__Auth=Entra` requires the Fulfillment
app registration and grants in `src/scripts/setup-entra.sh`. `Demo__NoUi=true` skips Angular.
The AppHost defaults to `Llm__Backend=Ollama`; use `Azure` with your own `Llm__Azure__Endpoint`,
`Llm__Azure__Deployment` and `Llm__Azure__ApiKey` in the agent environment for Azure OpenAI.

## Run the scenario

1. As **Bob**, ask *“Emma's desk on ORD-8472 was damaged. What could she get before Monday? Include collection.”*
   The investigation skill brings order details, availability and delivery options into the conversation.
   The demo uses fixed shipping estimates and 140 × 70 cm desks. No query holds stock.
2. Ask *“Request a replacement for ORD-8472 and award Emma 100 goodwill points.”* Confirm the proposed
   operations individually. Bob has `Orders.Place` but does not need permission to reserve inventory.
   The award ID is the order ID. The same award cannot increment the balance twice.
3. Sign out. The damaged order was seeded in Utrecht, which has no available oak desks. Fulfillment tries
   Amsterdam and obtains a time-limited hold. Its €45 surcharge exceeds the €20 allowance.
4. Sign in as **Alice Manager**. The pending offer is independent of the original conversation. Click
   **Investigate** to ask about cheaper options. **Approve** or **Decline** submits a decision about this
   particular offer. The model never sees the decision tool. In two browsers the second decision is stale.
5. Ask *“What is the current fulfillment status of ORD-8472?”* On approval, Inventory must still confirm
   the hold. Once ready, ask Alice Manager to ship the order. Decline or expiry releases the hold and leaves
   the order for support (`NeedsAttention`). Cancellation before dispatch releases even a confirmed reservation.

**Repeat:** submit a new order for `CUST-901`, one `DESK-OAK-140` at `UTR-01`. A `DESK-BLACK-140`
order at `UTR-01` exercises the local route with no manager decision. Each order has a single fulfillment
process. To replay the exact seeded order, restart the AppHost.
The sample creates the EF tables and seeds on first schema creation; it doesn't migrate an existing schema.

## Who owns what?

```mermaid
flowchart LR
    UI[Angular] --> Agent
    Agent -->|delegated MCP| Orders
    Agent -->|delegated MCP| Customer
    Agent -->|delegated MCP| Inventory
    Agent -->|delegated MCP| Fulfillment
    Orders -->|OrderReadyForFulfillment| Fulfillment
    Fulfillment <-->|hold, confirm, release| Inventory
    Fulfillment -->|ReadyForDispatch| Orders
    Orders -->|OrderCancelled / OrderDispatched| Inventory
    Orders -->|OrderCancelled / OrderDispatched| Fulfillment
    Fulfillment -.->|SignalR inbox invalidation| UI
```

- **Orders** (`5102`) accepts orders and replacements. REST and MCP use the same application operations.
  A transactional session enlists EF Core in the SQL persistence transaction with the outgoing event.
- **Inventory** (`5101`) owns reservations and quantity changes. A terminal order marker handles cancellation
  before reservation. An independent delayed command releases an unconfirmed hold even if Fulfillment is down.
- **Fulfillment** (`5104`) runs the [saga](../../src/EShop.Fulfillment/FulfillOrderSaga.cs) and owns its
  persistent status and pending work. The [BPMN model](../processes/fulfillment.bpmn) documents the business
  decisions. `OrderId` correlates the saga; `OfferId` identifies the decision. The projection survives saga
  completion. The SignalR channel only says *refresh*. Reconnect and polling retrieve pending work under
  the user's delegated identity. No business data is broadcast.
- **Customer** (`5103`) owns goodwill awards and notes. Neither is a prerequisite for fulfilling the order.
- **Agent** (`5100`) selects [skill instructions](../../src/EShop.Orchestrator/Skills) by matching terms
  in `SKILL.md` descriptions. The supported subset is plain, single-line `name` and `description` plus a
  Markdown body.

The three messaging endpoints use PostgreSQL queues, `ReceiveOnly`, SQL Persistence and the NServiceBus
outbox. Each endpoint runs one consumer at a time in this demo. Business data is in separate schemas;
the demo shares a database login for installation and runtime. Internal processing has no delegated user token.
This demonstrates process ownership, not separate production database grants or an autonomous agent identity.

## Test without a model

Start the AppHost with local authentication disabled for these REST checks:

```sh
Demo__Auth=None Demo__NoUi=true Demo__HoldSeconds=15 dotnet run --project src/EShop.AppHost
```

Once the agent is healthy, in another terminal:

```sh
node src/tests/fulfillment.mjs
node src/tests/fulfillment.mjs --expiry
```

These tests create orders and a goodwill award. They check actual stock before/after approval, decline,
cancellation and timeout, reject stale decisions and check repeat awards. They use the agent's `/api/work`
bridge to call the human-only MCP tool, without LLM inference. For a restart test, use the default 30-minute
hold and, while approval is pending, restart just the `fulfillment` resource from the Aspire dashboard. The
offer should have the same ID and expiry. The original chat session is not required.
