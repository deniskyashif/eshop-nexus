# Authentication & Authorization

How users sign in, how their identity reaches the MCP servers and where permissions are checked.

## Modes

| Mode | Sign-in | Tokens for the services | Use |
|---|---|---|---|
| `None` | none | none; nothing is checked | REST tests without a model |
| `Development` | pick a demo user | signed locally with a shared demo key | local demo, **not for production** |
| `Entra` | Microsoft Entra ID | On-Behalf-Of (OBO), one per service | a real tenant |

With Aspire, `Demo:Auth` selects the mode and the AppHost passes it to every service. It defaults to `Development`.

```sh
Demo__Auth=Entra dotnet run --project src/EShop.AppHost                        # one run
dotnet user-secrets set Demo:Auth Entra --project src/EShop.Orchestrator       # every run
dotnet user-secrets remove Demo:Auth --project src/EShop.Orchestrator          # back to Development
```

`Demo:Auth` overrides `Auth:Mode`. `Auth:Mode` applies only to a service started without the AppHost.

## Entra ID setup

```sh
az login --tenant <tenant-id-or-domain> --allow-no-subscriptions
./src/scripts/setup-entra.sh
```

You need permission to create applications and users and to grant admin consent. The script creates:

| App registration | Exposes | Notes |
|---|---|---|
| `eShop Nexus Chat` | nothing | the Angular SPA; redirects to `http://localhost:4200` |
| `eShop Nexus Orchestrator` | `Chat.Access` scope | the API the browser calls; the only app with a secret |
| `eShop Nexus Inventory`, `Orders`, `Customer`, `Fulfillment` | `access_as_user` scope, app roles | one per MCP server |

It also grants admin consent, assigns `Tools.Discover` to the orchestrator and creates the demo users
`nexus-{alice,bob,carol,dave}@<tenant domain>` with their roles. The Azure CLI is pre-authorized for `Chat.Access`, so
you can get a token for manual calls with `az account get-access-token --scope api://<orchestrator-id>/Chat.Access`.

| Setting | Where |
|---|---|
| Tenant ID, client IDs, API URIs (`api://<client-id>`) | `appsettings.Auth.json` in each service and the orchestrator (git-ignored) |
| `AzureAd:ClientSecret` | the orchestrator's user secrets; valid for one year |

The script is safe to re-run. It reuses existing objects and replaces a stored secret that has expired or belongs to
another app registration. `--rotate-secret` forces a new one.

### Start over

```sh
./src/scripts/teardown-entra.sh            # asks for confirmation
./src/scripts/teardown-entra.sh --purge    # also empties them from Entra's 30-day recycle bin
```

This deletes the app registrations, service principals and demo users, the local `appsettings.Auth.json` files
(including build output) and the stored client secret. It matches the app names above and user names starting with
`nexus-alice@`, `nexus-bob@` and so on, so check the list it prints. `--keep-users` leaves the users. It stops if the
local settings belong to another tenant than the one `az` is signed in to.

## Token flow

```mermaid
sequenceDiagram
    participant UI as Workbench
    participant E as Entra ID<br/>(or dev issuer)
    participant O as Orchestrator
    participant S as MCP server<br/>(Orders)

    UI->>E: Sign in
    E-->>UI: Token for the orchestrator (Chat.Access)
    UI->>O: POST /api/chat + token
    O->>E: On-behalf-of exchange for Orders
    E-->>O: Token for Orders, with the user's Orders roles
    O->>S: tools/call + Orders token
    Note over S: Validate the token, check the tool's role
    S-->>O: Result or "Forbidden: …"
    O-->>UI: Progress and reply
```

In **Entra** mode:

- The incoming token is for the orchestrator. It carries no business roles.
- For each server the orchestrator requests `api://<server-client-id>/.default` on behalf of the user. The resulting
  token has that server as its audience and only the roles assigned on that app.
- Every API accepts v2 tokens only: the audience is its client ID and the issuer is the tenant's `/v2.0` issuer.
- MSAL caches the tokens in memory.

In **Development** mode the orchestrator issues the tokens itself (`Auth:Development:Users`). The sign-in token holds
all the user's roles for 8 hours. Each downstream token copies them, takes the server's audience and lasts 10 minutes.
The signing key is in the source code, so anyone can create a token.

`McpAuthHandler` (`Auth/DownstreamTokens.cs`) attaches the token to each MCP request: the user's while handling a
request, otherwise the orchestrator's own.

Services do not call each other with user tokens. Orders, Inventory and Fulfillment exchange RabbitMQ messages, which
carry no token.

## Tool discovery

At startup there is no user, so the orchestrator lists each server's tools with its own identity (client credentials
in Entra mode). `tools/list` requires the `Tools.Discover` application role, which only the orchestrator holds. A user
token cannot list tools, and the orchestrator's token cannot call tools that require a user role.

## Roles

| User | Inventory | Orders | Customer | Fulfillment |
|---|---|---|---|---|
| Alice (Store Manager) | Read | Read, Place, Cancel, Fulfill | Read, Write, Loyalty | Read, Approve |
| Bob (Support Agent) | Read | Read, Place, Cancel | Read, Write, Loyalty | Read |
| Carol (Warehouse Clerk) | Read | Read, Fulfill | — | Read |
| Dave (Analyst) | Read | Read | Read | Read |

A role value is `{Server}.{Permission}`, e.g. `Orders.Cancel`.

| Role | MCP tools |
|---|---|
| `Inventory.Read` | `ListInventory`, `GetStockLevel`, `FindAlternatives` |
| `Orders.Read` | `ListOrders`, `GetOrderDetails` |
| `Orders.Place` | `PlaceOrder`, `RequestReplacement` |
| `Orders.Cancel` | `CancelOrder` |
| `Orders.Fulfill` | `ShipOrder` |
| `Customer.Read` | `ListCustomers`, `GetCustomerProfile`, `InvestigateCustomerHistory` |
| `Customer.Write` | `CreateCustomer`, `LogInteraction` |
| `Customer.Loyalty` | `AwardGoodwillPoints` |
| `Fulfillment.Read` | `GetStatus`, `GetDeliveryOptions` |
| `Fulfillment.Approve` | `ListPendingApprovals`, and approving or declining through HTTP |

## Where permissions are checked

### 1. The orchestrator offers only allowed tools

`ToolAccessProvider` (`Auth/ToolAccess.cs`) acquires the token for each server and reads its `roles` claim, once per
request. If a token cannot be acquired, the user gets no access to that server.

`ToolContextProvider` then:

- leaves out tools the user may not use, and skills that mention one of them;
- tells the model which actions are unavailable and which role is missing, so that it can say so;
- during a read-only investigation, offers only read-only tools.

A tool can also declare tools of other servers that it uses (`_meta` key `eshop.nexus/uses`). The user then needs their
roles too. None of the current tools does.

### 2. Each server enforces its own rules

This is the security boundary. A tool declares its role:

```csharp
[McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Read")]
[McpServerTool(Name = "GetOrderDetails", ReadOnly = true)]
public async Task<Order> GetOrderDetails(string orderId)
```

`Shared/McpRoleAuthorization.cs` requires a valid token on `/mcp` and checks the role on every `tools/call`. The REST
routes require the same roles (`RequireRole` in `Shared/Endpoint.cs`) and answer `401` or `403`.

### 3. The Work API acts as the manager

`GET /api/work` and the approve and decline routes exchange the signed-in user's token for a Fulfillment token.
Fulfillment requires `Fulfillment.Approve`. No model is involved.

## Confirmation is not authorization

Tools that change state also need the user's confirmation (`Tools:Approval`). A confirmation is recorded in the session
before the tool runs and can be used only once. If a turn is interrupted, the outcome is unknown and the user has to
check the current state and ask again. A confirmation never replaces a manager's business approval.

## Sessions and anonymous endpoints

Chat sessions are stored in PostgreSQL with their owner's ID. Every read and lease is scoped to that owner; anyone else
gets `404`.

With auth on, the orchestrator's `/api` routes need a bearer token. These do not:

- `GET /api/auth/config`, which tells clients how to sign in;
- `POST /api/auth/dev-token` (Development mode only);
- `/health`;
- `/work-updates`, a SignalR hub that sends `WorkChanged` without any data.

MCP servers run in stateless mode when auth is on, because each request can come from a different user.

## When access is denied

A server answers a denied tool call with an MCP error:

```text
Forbidden: Dave Analyst (Read-only Analyst) does not have the 'Orders.Cancel' role required for CancelOrder.
```

The streaming chat API also emits `{"type":"forbidden","tool":"Orders_CancelOrder","message":"Forbidden: …"}`.
Normally the model never gets this far, because the tool was not offered.

## Troubleshooting

| Symptom | Check |
|---|---|
| Startup says `AzureAd:TenantId` and `AzureAd:ClientId` are required | Run `setup-entra.sh`; every service needs its `appsettings.Auth.json` |
| Orchestrator fails to start while listing tools | Admin consent and the `Tools.Discover` assignment; re-run `setup-entra.sh` |
| `401` in Entra mode | The `Token rejected` log entry shows the token's version, audience and issuer |
| Client secret errors | Re-run `setup-entra.sh`, with `--rotate-secret` if needed |
| A tool is missing for a user | `GET /api/info` shows their roles per server, or ask the agent "What may I do?" |

A new role assignment applies to newly issued tokens. Sign out and restart the AppHost to drop cached ones.

## Code

| Concern | File (under `src/`) |
|---|---|
| Settings and JWT validation | `Shared/EShopAuth.cs` |
| Role checks on MCP servers | `Shared/McpRoleAuthorization.cs` |
| Orchestrator auth and sign-in endpoints | `EShop.Orchestrator/Auth/AuthSetup.cs` |
| Downstream tokens | `EShop.Orchestrator/Auth/DownstreamTokens.cs` |
| The user's roles | `EShop.Orchestrator/Auth/ToolAccess.cs` |
| Sign-in in the workbench | `chat-client/src/app/auth.service.ts` |

See also [Architecture](../ARCHITECTURE.md) and [Chat Session](./chat-session.md).
