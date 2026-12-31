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
| [Ollama](https://ollama.com/download) | Any recent version, running | The default local model; not needed with Azure OpenAI or another OpenAI-compatible server |

You don't need to install PostgreSQL, RabbitMQ or the Angular CLI. Aspire pulls the first two as Docker images and
installs the workbench's npm packages. Entra ID sign-in also needs the
[Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli).

### Run

Download the default model once, with Ollama running:

```sh
ollama pull qwen3:1.7b
```

Then, from the repository root:

```sh
dotnet run --project src/EShop.AppHost
```

Open the workbench at http://localhost:4200. Aspire runs only PostgreSQL and RabbitMQ in containers; the services,
orchestrator and workbench are built and run from source. Ports 4200 and 5100–5104 must be free. The database and
broker have no persistent volume and start fresh when Aspire starts again.

## Configuration and secrets

No secrets are stored in the repository. The quick start uses local demo identities and a local Ollama; it needs no
provider configuration. The PostgreSQL database and RabbitMQ broker are disposable Aspire resources. Chat sessions
persist in PostgreSQL for the lifetime of the run and are cleared with the database when Aspire stops.

**Azure OpenAI instead of Ollama**

Set `Llm__Backend=Azure`. The endpoint, deployment and API key can come from `EShop.Orchestrator` user secrets
(`Llm:Azure:Endpoint`, `Llm:Azure:Deployment`, `Llm:Azure:ApiKey`) or from environment variables, which take precedence:

```sh
export Llm__Backend=Azure
export Llm__Azure__Endpoint='https://<resource>.services.ai.azure.com/'
export Llm__Azure__Deployment='<deployment-name>'
export Llm__Azure__ApiKey='<key>'
dotnet run --project src/EShop.AppHost
```

**Microsoft Entra ID authentication**

Run the setup (requires the Azure CLI), then start with Entra ID:

```sh
az login --tenant <tenant-id-or-domain> --allow-no-subscriptions
./src/scripts/setup-entra.sh
Demo__Auth=Entra dotnet run --project src/EShop.AppHost
```

The setup creates app registrations, roles and demo users, writes the git-ignored `appsettings.Auth.json` files, and
stores the client secrets of the orchestrator and Orders services in user secrets. Use `--rotate-secret` to issue new
secrets.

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

[Architecture](doc/ARCHITECTURE.md) · [Walkthroughs](doc/README.md) ·
[Configuration, auth and APIs](src/README.md) ·
[Process model](doc/processes/fulfillment.bpmn) · [Saga](src/EShop.Fulfillment/FulfillOrderSaga.cs)
