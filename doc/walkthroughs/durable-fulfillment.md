# The delayed desk: a durable fulfillment demo

Bob in customer support is helping the customer Emma. Alice Manager is a different person with permission to
approve exceptional shipping costs. Only the latter can make the decision. The agent can investigate for either user.

## Start from the repository root

Install the [prerequisites](../../README.md#prerequisites) and
[configure the model](../../README.md#configure-the-model). With Docker running, start from the repository root:

```sh
dotnet run --project src/EShop.AppHost
```

Aspire builds and runs the four ASP.NET Core services, the orchestrator and the Angular workbench from source, and
starts PostgreSQL and RabbitMQ in containers. These have no persistent volume and are discarded when Aspire stops.
Every run starts with fresh seed data and no chat sessions. Open http://localhost:4200. NServiceBus is subject to
[Particular's licensing terms](https://particular.net/pricing).

The default `Demo__Auth=Development` uses local demo personas. Set `Demo__Auth=Entra` after running
`src/scripts/setup-entra.sh`. `Demo__NoUi=true` skips the Angular workbench.

## Run the scenario

1. As **Bob**, ask *“Emma's desk on ORD-8472 was damaged. What could she get before Monday? Include collection.”*
   The investigation skill brings order details, availability and delivery options into the conversation.
   The demo uses fixed shipping estimates and 140 × 70 cm desks. No query holds stock.
2. Ask *“Request an oak replacement for ORD-8472 by January 3, 2027, and award Emma 100 goodwill points.”* Confirm the proposed
   operations individually. The product and requested date flow through the Orders event into Fulfillment. Bob has `Orders.Place` but does not need permission to reserve inventory.
   Each order allows one goodwill award. Repeating it does not increment the balance again.
3. Sign out. The damaged order was seeded in Utrecht, which has no available oak desks. Fulfillment tries
   Amsterdam and obtains a time-limited hold. Its €45 surcharge exceeds the €20 allowance. A route that would arrive
   after the requested date is skipped; if none remains, the order is left for support without holding stock.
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

The delayed desk scenario takes two parts. In both, solid arrows are MCP or HTTP requests, dashed arrows are
responses or notifications, and open arrowheads are RabbitMQ messages.

**1. Bob investigates and requests a replacement**

```mermaid
sequenceDiagram
    actor Bob
    participant A as Orchestrator<br/>(agent)
    participant C as Customer
    participant O as Orders
    participant F as Fulfillment
    participant I as Inventory

    Bob->>A: What could Emma get before Monday?
    A->>O: GetOrderDetails
    O-->>A: Damaged oak desk, UTR-01
    A->>F: GetStatus
    F-->>A: No fulfillment record yet
    A->>I: FindAlternatives
    I-->>A: Oak in Amsterdam, black in Utrecht
    A->>F: GetDeliveryOptions
    F-->>A: Dates, costs, approval needed
    A-->>Bob: Options (nothing is held)

    Bob->>A: Request oak replacement + award 100 points
    A-->>Bob: Confirm each operation
    Bob->>A: Confirm
    A->>O: RequestReplacement
    O-)F: OrderReadyForFulfillment (outbox)
    O-->>A: Accepted
    A->>C: AwardGoodwillPoints
    C-->>A: Awarded
    A-->>Bob: Replacement accepted, points awarded
```

**2. The process continues after Bob signs out**

```mermaid
sequenceDiagram
    actor Alice as Alice Manager
    participant A as Orchestrator<br/>(Work API + agent)
    participant O as Orders
    participant F as Fulfillment<br/>(saga)
    participant I as Inventory

    F-)I: HoldStock (UTR-01)
    I-)F: HoldResult: no stock
    F-)I: HoldStock (AMS-01)
    I-)F: HoldResult: held until expiry
    Note over F: €45 exceeds the €20 allowance<br/>AwaitingApproval
    F-)A: ShippingExpenseApprovalRequested
    A-->>Alice: WorkChanged (SignalR)

    Alice->>A: GET /api/work
    A->>F: GET /pending-approvals
    F-->>A: Pending offer
    A-->>Alice: Pending offer

    alt Alice approves
        Alice->>A: Approve
        A->>F: POST /shipping-offers/{offerId}/approve
        F-)I: ConfirmHold
        I-)F: Confirmation
        F-)O: ReadyForDispatch
        Alice->>A: Ship the order (and confirm)
        A->>O: ShipOrder
        O-)I: OrderDispatched
        O-)F: OrderDispatched
    else Alice declines or the offer expires
        Note over Alice,F: A decline goes through the Work API, expiry is a saga timeout
        F-)I: ReleaseHold
        I-)F: HoldReleased
        Note over F: NeedsAttention (support takes over)
    end
```

Cancelling an order before dispatch publishes `OrderCancelled` to Inventory and Fulfillment, which releases any hold.

- **Orders** (`5102`) accepts orders and replacements. REST and MCP use the same application operations.
  A transactional session enlists EF Core in the SQL persistence transaction with the outgoing RabbitMQ event.
- **Inventory** (`5101`) owns reservations and quantity changes. A terminal order marker handles cancellation
  before reservation. An independent delayed command releases an unconfirmed hold even if Fulfillment is down.
- **Fulfillment** (`5104`) runs the [saga](../../src/EShop.Fulfillment/FulfillOrderSaga.cs) and owns its
  persistent status and pending work. The [BPMN model](../processes/fulfillment.bpmn) documents the business
  decisions. `OrderId` correlates the saga; `OfferId` identifies the decision. The projection survives saga
  completion. Fulfillment publishes an event when an offer starts or stops awaiting a decision; the orchestrator
  relays `WorkChanged` over SignalR.
  The notification contains no business data. Reconnect and polling retrieve pending work through the Work API under
  the manager's delegated identity. The Work API submits decisions through Fulfillment's HTTP API, not an agent tool.
- **Customer** (`5103`) owns goodwill awards and notes. Neither is a prerequisite for fulfilling the order.
- **Agent** (`5100`) selects [skill instructions](../../src/EShop.Orchestrator/Skills) by matching terms
  in `SKILL.md` descriptions. The supported subset is plain, single-line `name` and `description` plus a
  Markdown body.

Orders, Inventory, Fulfillment and the orchestrator use RabbitMQ transport with `ReceiveOnly`; SQL Persistence and the
NServiceBus outbox remain in PostgreSQL. Business data, saga state, outbox records and chat sessions use separate
schemas. The database and broker are Docker resources without persistent volumes. Internal process work uses service
authority, not a stored user token. This demo shows process ownership, not separate production database grants or a
dedicated autonomous agent identity.

The orchestrator stores MAF session snapshots, owner IDs and pending interaction state in PostgreSQL. A database lease
serializes turns across orchestrator instances. These chat sessions survive an orchestrator restart but not an Aspire
shutdown, because the whole database is intentionally disposable.

## Test without a model

Start the AppHost with local authentication disabled for these REST checks. No model is called, so placeholder
settings are enough:

```sh
Llm__Model=none Llm__ApiKey=none Demo__Auth=None Demo__NoUi=true Demo__HoldSeconds=15 \
    dotnet run --project src/EShop.AppHost
```

Once the services are healthy, in another terminal:

```sh
node src/tests/fulfillment.mjs
node src/tests/fulfillment.mjs --expiry
node src/tests/fulfillment.mjs --missed-date    # restart the AppHost first: it uses the seeded order
```

These tests create orders and a goodwill award. They check actual stock before/after approval, decline,
cancellation and timeout, reject stale decisions and check repeat awards. `/api/work` calls Fulfillment's HTTP
business-decision API directly; no model inference or agent tool is involved. For a restart test, use the default
30-minute hold and, while approval is pending, restart just the `fulfillment` resource from the Aspire dashboard.
The offer should have the same ID and expiry. The original chat session is not required.
