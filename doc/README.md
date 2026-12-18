# Documentation

Setup, configuration and example prompts are in [src/README.md](../src/README.md).

## Overview

- [ARCHITECTURE.md](./ARCHITECTURE.md): services, request flow, code layout, shared REST/MCP state, LLM and MCP config

## Walkthroughs

Detailed walkthroughs of how the system works at runtime.

- [Chat session](./walkthroughs/chat-session.md): a chat turn end to end, from session setup and tool selection
  to MCP calls, approvals, pauses and streaming
- [Authentication and authorization](./walkthroughs/auth.md): tokens and roles in practice, including on-behalf-of
  exchange, role checks and Entra vs. Development modes
- [Durable fulfillment](./walkthroughs/durable-fulfillment.md): running the Aspire demo, the delayed-desk scenario
  and the fulfillment saga

## Not in this folder

- `src/EShop.Orchestrator/Playbooks/*.md` are runtime inputs for the agent, not documentation. They stay with the
  orchestrator because the build copies them to its output directory.
- `src/chat-client/README.md` covers the Angular client.

The orchestrator's learning mode (`Guide_` tools) reads `ARCHITECTURE.md` and `walkthroughs/` at runtime. The files are
copied by `src/EShop.Orchestrator/EShop.Orchestrator.csproj`, and topics are listed in
`src/EShop.Orchestrator/Guide/GuideDocs.cs`. Update both when adding or renaming a document.
