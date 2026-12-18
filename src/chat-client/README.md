# Chat client

Angular UI for eShop.Nexus. From this directory:

```sh
npm ci
npm start
```

Open http://localhost:4200. Launch the whole demo with `dotnet run --project ../EShop.AppHost`.

The dev server proxies `/api` to `ORCHESTRATOR_URL` (default http://localhost:5100).
Chat uses NDJSON progress events and retains a server-side conversation until
you choose **New chat**. The service also provides `send()` for JSON chat requests.

`npm run build` creates the production bundle under `dist/`. Router and Prettier
are available; editor-specific `.vscode/` settings are ignored by git.

See [the demo README](../README.md) for configuration and example prompts.
