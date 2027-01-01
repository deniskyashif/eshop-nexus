# eShop.Nexus

An AI agent that coordinates several application services over MCP,
with end-to-end user identity and durable, long-running order fulfillment.

![The workbench: a support agent asks about a damaged desk and gets replacement options](doc/images/workbench.png)

> **Read this first:** [Anatomy of an Orchestrator Agent](https://deniskyashif.com/2027/01/01/anatomy-of-an-orchestrator-agent/)
> explains the problem this project addresses and the design behind it. Check it out before working on the demo.

You can use it in two ways:

- **Try it:** run this implementation with the [quick start](#quick-start), then walk through the
  [scenarios](#try-it-scenarios).
- **Build your own:** give [doc/SPEC.md](doc/SPEC.md) to a coding agent and rebuild the project with the tech stack of
  your choice.

## What it demonstrates

- An orchestrator agent that exposes the Orders, Inventory and Customer services as MCP tools
- Identity propagation from user to orchestrator to MCP servers (token exchange); each server enforces its own authorization
- Per-user and per-role tool visibility
- A durable fulfillment saga (RabbitMQ transport, PostgreSQL persistence and NServiceBus outbox) that continues after the user's session ends
- A human approval step handed from one user to another
- A bounded context with its own agent behind a tool, which asks the user a question through MCP elicitation

## Quick start

### Prerequisites

Install these on your machine first:

| Dependency | Version | Used for |
|---|---|---|
| [.NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | 10.0 | Building and running the AppHost, services and orchestrator |
| [Node.js](https://nodejs.org/) with npm | 22.22.3+, 24.15+ or 26+ | Building and serving the Angular workbench |
| [Docker](https://docs.docker.com/get-started/get-docker/) | Any recent version, running | PostgreSQL and RabbitMQ containers |
| [OpenAI](https://platform.openai.com/) or [Azure OpenAI](https://learn.microsoft.com/azure/ai-foundry/openai/) | An API key | The language model: a reasoning model that supports tool calling |

You don't need to install PostgreSQL, RabbitMQ or the Angular CLI. Aspire pulls the first two as Docker images and
installs the workbench's npm packages. Entra ID sign-in also needs the
[Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli).

### Configure the model

The agent uses the Responses API of OpenAI or Azure OpenAI. Store your settings in the .NET user secrets of
`EShop.Orchestrator`, from the repository root. Model usage is billed by your provider.

**OpenAI**

```sh
dotnet user-secrets set Llm:Model '<model-name>' --project src/EShop.Orchestrator
dotnet user-secrets set Llm:ApiKey '<key>' --project src/EShop.Orchestrator
```

**Azure OpenAI.** The model is your deployment name, and the endpoint must end in `/openai/v1/`.

```sh
dotnet user-secrets set Llm:Endpoint 'https://<resource>.services.ai.azure.com/openai/v1/' --project src/EShop.Orchestrator
dotnet user-secrets set Llm:Model '<deployment-name>' --project src/EShop.Orchestrator
dotnet user-secrets set Llm:ApiKey '<key>' --project src/EShop.Orchestrator
```

### Run

```sh
dotnet run --project src/EShop.AppHost
```

Open the workbench at http://localhost:4200. It uses local demo users. Aspire runs only PostgreSQL and RabbitMQ in
containers; the services, orchestrator and workbench are built and run from source. Ports 4200 and 5100–5104 must be
free. The database and broker have no persistent volume and start fresh when Aspire starts again.

## Configuration and secrets

| Setting | Purpose |
|---|---|
| `Llm:Model` | Model name (OpenAI) or deployment name (Azure OpenAI). Required |
| `Llm:ApiKey` | API key. Required |
| `Llm:Endpoint` | API base URL. Leave unset for OpenAI |

`Llm:Endpoint` and `Llm:Model` can also go in
[`src/EShop.Orchestrator/appsettings.json`](src/EShop.Orchestrator/appsettings.json). The file is tracked by git, so
don't put keys in it. User secrets override it, and environment variables override both. Use `__` instead of `:` in
their names, e.g. `Llm__Model`. Restart Aspire after a change.

**Microsoft Entra ID authentication**

Run the setup (requires the Azure CLI), then start with Entra ID:

```sh
az login --tenant <tenant-id-or-domain> --allow-no-subscriptions
./src/scripts/setup-entra.sh
Demo__Auth=Entra dotnet run --project src/EShop.AppHost
```

The setup creates app registrations, roles and demo users, writes the git-ignored `appsettings.Auth.json` files, and
stores the orchestrator's client secret in user secrets. It is safe to re-run. Use `--rotate-secret` to issue a new
secret. To use Entra ID on every run without the variable:
`dotnet user-secrets set Demo:Auth Entra --project src/EShop.Orchestrator`.

To delete the app registrations, demo users, local settings and client secret, so that you can start over:

```sh
./src/scripts/teardown-entra.sh            # asks for confirmation
./src/scripts/teardown-entra.sh --purge    # also removes them from Entra's 30-day recycle bin
```

## Try it: scenarios

Type the quoted prompts in the workbench, and confirm each change the agent proposes. The wording doesn't have to
match, and replies vary by model.

Scenarios 1–5 run a long-running process. To follow along, see the diagrams for
[order fulfillment](doc/processes/README.md#fulfill-an-order) and
[stock holds](doc/processes/README.md#hold-stock).

| User | Role | Can change |
|---|---|---|
| **Alice Manager** | Store Manager | Everything, including shipping expense approvals |
| **Bob** | Support Agent | Orders (place, cancel, replace), customers, goodwill points |
| **Carol** | Warehouse Clerk | Dispatch orders. Cannot see customers |
| **Dave** | Analyst | Nothing (read-only) |

The demo data is one customer (Emma, `CUST-901`), one damaged order (`ORD-8472`) and a little stock. Changes add up
across scenarios. Restart Aspire to start over.

### 1. The delayed desk: replacement with a manager's approval

1. As **Bob**: *"Emma's desk on ORD-8472 was damaged. What could she get before Monday? Include collection."*
2. *"Request an oak replacement for ORD-8472 and award Emma 100 goodwill points."*
3. Sign in as **Alice Manager** and approve the €45 warehouse offer in the work inbox. It expires after 30 minutes.
4. *"What is the fulfillment status of ORD-8472?"* Once it's ready for dispatch: *"Ship ORD-8472."*

`ORD-8472` can be replaced only once per run.

![A confirmation card showing the order and product of a proposed replacement](doc/images/confirmation.png)

### 2. From order to dispatch, without approval

1. As **Bob**: *"Place an order for customer CUST-901: one DESK-BLACK-140 from UTR-01."* Note the order number.
2. Sign in as **Carol**: *"What is the fulfillment status of order `<order number>`?"* The desk is in stock locally,
   so no approval is needed.
3. *"Ship order `<order number>`."*

### 3. A manager says no

1. As **Bob**: *"Place an order for customer CUST-901: one DESK-OAK-140 from UTR-01."* Utrecht has no oak desks,
   so fulfillment holds one in Amsterdam, at extra cost.
2. *"How many DESK-OAK-140 are left in AMS-01?"*
3. Sign in as **Alice Manager** and decline the offer in the work inbox.
4. Ask for the order's status and the stock again. The hold is released and the order needs attention.

### 4. Out of stock everywhere

As **Bob**: *"Place an order for customer CUST-901: one DESK-WHITE-140 from UTR-01."* The order is accepted, but ask
for its status: neither warehouse has the desk, so it needs attention. *"What alternatives are in stock?"*

### 5. Change of mind

1. As **Bob**: *"How many DESK-BLACK-140 are in UTR-01?"*, then
   *"Place an order for customer CUST-901: one DESK-BLACK-140 from UTR-01."*
2. *"Cancel that order."*
3. Check the stock again. The reserved desk is back.

### 6. A new customer

As **Bob**:

1. *"Create a customer named Noah."*
2. *"Place an order for Noah: one LAPTOP-01 from CHI-01."*
3. *"Log that Noah asked for an email when the laptop ships."*
4. *"Show Noah's profile."*

### 7. What was Emma promised?

1. As **Bob**: *"What compensation was Emma promised for ORD-8472, if any?"*
2. The Customer service asks whether to investigate a refund, goodwill points or both. Pick one.
3. Its own agent searches Emma's calls, emails and chats. Expect 100 goodwill points promised on call `CALL-2031`,
   and a refund that Emma asked for but nobody promised.

### 8. What am I allowed to do?

- As **Dave**: *"Give me a business overview."*, then *"Cancel ORD-8472."*
- As **Carol**: *"List all customers."*
- As **Bob**: *"Ship ORD-8472."*

The agent refuses what the user's roles don't allow and names the missing role. Ask *"What can I do, and why?"* for
the full picture, or *"How does fulfillment work?"* to have the system explain itself.

No model? See the [model-free tests](doc/walkthroughs/durable-fulfillment.md#test-without-a-model).

## Repository layout

| Path | Purpose |
|---|---|
| `src/EShop.AppHost` | Aspire host that starts everything |
| `src/EShop.Orchestrator` | Agent and MCP client |
| `src/EShop.Orders`, `EShop.Inventory`, `EShop.Customer` | Domain services (MCP + REST) |
| `src/EShop.Fulfillment` | Durable fulfillment saga |
| `src/chat-client` | Angular workbench |
| `doc/` | Architecture, walkthroughs, process diagrams |

## Documentation

[Architecture](doc/ARCHITECTURE.md) · [Chat session](doc/walkthroughs/chat-session.md) ·
[Authentication](doc/walkthroughs/auth.md) ·
[Durable fulfillment](doc/walkthroughs/durable-fulfillment.md) ·
[Configuration, auth and APIs](src/README.md) ·
[Process diagrams](doc/processes/README.md) · [Saga](src/EShop.Fulfillment/FulfillOrderSaga.cs) ·
[Specification](doc/SPEC.md)
