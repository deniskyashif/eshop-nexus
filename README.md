# eShop.Nexus

A proof of concept of an AI agent that coordinates several .NET 10 services over MCP,
with end-to-end user identity and durable, long-running order fulfillment.

## What it demonstrates

- An orchestrator agent that exposes the Orders, Inventory and Customer services as MCP tools
- Identity propagation from user to orchestrator to MCP servers (token exchange); each server enforces its own authorization
- Per-user and per-role tool visibility
- A durable fulfillment saga (PostgreSQL + NServiceBus) that continues after the user's session ends
- A human approval step handed from one user to another

## Quick start

Requires .NET 10, Node.js/npm, a container runtime (or an existing PostgreSQL), and
[Ollama](https://ollama.com) for live chat (`ollama pull qwen3:8b`).

```sh
dotnet run --project src/EShop.AppHost
```

Open the chat client at http://localhost:4200.

## Configuration and secrets

No secrets are stored in the repository. The default run uses no authentication and a local Ollama model,
so it needs no configuration. Secrets are kept with [`dotnet user-secrets`](https://learn.microsoft.com/aspnet/core/security/app-secrets),
which are loaded in the Development environment (the default under Aspire).

**Azure OpenAI instead of Ollama**

```sh
p=src/EShop.Orchestrator/EShop.Orchestrator.csproj
dotnet user-secrets set Llm:Azure:Endpoint   https://<resource>.services.ai.azure.com/ --project $p
dotnet user-secrets set Llm:Azure:Deployment <deployment-name> --project $p
dotnet user-secrets set Llm:Azure:ApiKey     <key> --project $p
Llm__Backend=Azure dotnet run --project src/EShop.AppHost
```

**Microsoft Entra ID authentication**

Run `src/scripts/setup-entra.sh` (requires the Azure CLI and `az login`). It creates the app registrations, roles and
demo users, writes the git-ignored `appsettings.Auth.json` files, and stores the client secrets of the orchestrator and
Orders services in user-secrets (`AzureAd:ClientSecret`). Then start with `Demo__Auth=Entra`.
Use `--rotate-secret` to issue new secrets.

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
| `src/chat-client` | Angular chat UI |
| `doc/` | Architecture, walkthroughs, BPMN process models |

## Documentation

[Architecture](doc/ARCHITECTURE.md) · [Walkthroughs](doc/README.md) ·
[Configuration, auth and APIs](src/README.md) ·
[Process model](doc/processes/fulfillment.bpmn) · [Saga](src/EShop.Fulfillment/FulfillOrderSaga.cs)
