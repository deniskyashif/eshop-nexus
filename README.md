# eShop.Nexus

A proof of concept of an AI agent that coordinates several .NET 10 services over MCP,
with end-to-end user identity and durable, long-running order fulfillment.

## What it demonstrates

- An orchestrator agent that exposes the Orders, Inventory and Customer services as MCP tools
- Identity propagation from user to orchestrator to MCP servers (token exchange); each server enforces its own authorization
- Per-user and per-role tool visibility
- A durable fulfillment saga (RabbitMQ transport, PostgreSQL persistence and NServiceBus outbox) that continues after the user's session ends
- A human approval step handed from one user to another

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

## Try it: the delayed desk

1. Sign in as **Bob** and investigate order `ORD-8472`.
2. Request a replacement.
3. Sign in as **Alice Manager** and decide on the €45 warehouse offer.
4. Fulfillment completes without either user's session.

No model? See the [model-free tests](doc/walkthroughs/durable-fulfillment.md).

## Repository layout

| Path | Purpose |
|---|---|
| `src/EShop.AppHost` | Aspire host that starts everything |
| `src/EShop.Orchestrator` | Agent and MCP client |
| `src/EShop.Orders`, `EShop.Inventory`, `EShop.Customer` | Domain services (MCP + REST) |
| `src/EShop.Fulfillment` | Durable fulfillment saga |
| `src/chat-client` | Angular workbench |
| `doc/` | Architecture, walkthroughs, BPMN process models |

## Documentation

[Architecture](doc/ARCHITECTURE.md) · [Chat session](doc/walkthroughs/chat-session.md) ·
[Authentication](doc/walkthroughs/auth.md) ·
[Durable fulfillment](doc/walkthroughs/durable-fulfillment.md) ·
[Configuration, auth and APIs](src/README.md) ·
[Process model](doc/processes/fulfillment.bpmn) · [Saga](src/EShop.Fulfillment/FulfillOrderSaga.cs)
