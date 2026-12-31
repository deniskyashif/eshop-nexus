# Workbench

Angular UI for eShop.Nexus. Requires Node.js 22.22.3+, 24.15+ or 26+ with npm; the Angular CLI is installed
with the npm packages.

From the repository root, launch the complete demo with:

```sh
dotnet run --project src/EShop.AppHost
```

Open http://localhost:4200.

The development server proxies `/api` and `/work-updates` to `ORCHESTRATOR_URL`, which the AppHost sets
(see `proxy.conf.js`).
Chat uses NDJSON progress events and retains a server-side conversation until
you choose **New chat**. The service also provides `send()` for JSON chat requests.

The AppHost runs `npm install` and `npm start`, so source changes reload in the browser. Editor-specific `.vscode/`
settings are ignored by git.

See [the demo README](../README.md) for configuration and example prompts.
