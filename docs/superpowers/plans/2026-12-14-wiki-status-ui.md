# Wiki status UI implementation plan

**Status** — Implemented, 14 December 2026

Give the vault owner one place to see what has been ingested, where unfinished work stopped and what the wiki knows about the next step. Today that requires joining several CLI results by ID. The first release is a read-only view over those same results, served by the existing binary.

## What the owner sees

Run `wiki serve --vault <path>` and open the printed local URL. One page has four views. Start on **Overview** with the vault name, last successful refresh time and a manual refresh button.

| View | First thing visible | Drill-down |
|---|---|---|
| Overview | Counts at Registered → Summarized → Integrated → Linted, unfinished sources, open issues and pending decisions | Select a stage to filter Sources. Select an issue or review count to open that queue. |
| Sources | Title, category, source status, ingest stage and date added. Show unfinished work first and offer stage, category and status filters. | Select a row to see the next requirement, remaining steps, known timestamps, citing summaries, other citing pages, recorded touched IDs and related issues. |
| Issues | Open findings by default, with kind, subject, occurrences and last seen | Show the recorded detail and resolution note where present. Allow switching to resolved findings. |
| Reviews | Pending pages and persona changes plus open category and schema proposals | Show the existing diff, reason or proposal text where supplied. Label a new page as a creation when it has no diff. |

Use the same source list and detail panel from Overview and Sources. When there is no unfinished work, show the most recently added sources and keep the queues visible. Label dates by what they record. Preserve selection and filters across refreshes.

### What “stuck” means

The ledger records progress. The external agent owns execution. A recorded stage alone cannot establish whether an agent is running, waiting or has failed.

For example, a source at **Registered** with no citing summary and no related finding would show the following.

> **Next step** — Create a summary that cites this source.
>
> **Citing summaries** — None
>
> **Why is it waiting?** — No reason recorded.
>
> **Registered** — 14 December, 09:20 UTC

Where findings exist, show their recorded details under **Related issues**. A resume plan describes expectations, even when the artifact already exists. Never label an item failed because of its age, equate a related issue with the cause of a halt, or claim that Linted means issue-free. Files that never registered are outside the inventory.

## Implementation sequence

### 1. Build the read model and prove parity

- [x] Add fixture tests under `tests/Wiki.Tests/Dashboard/` covering one source in each stage, a retraction, missing history, a missing ledger entry, issues and all four review kinds. Include an empty vault.
- [x] Add a small query layer under `src/Wiki/Dashboard/`. Reuse the services and stores below. Keep ID joins, filtering and display projections here. Leave ingest rules in [IngestService](../../../src/Wiki/Services/IngestService.cs).

| Existing CLI reads | Implementation |
|---|---|
| `source list`, `ingest status <id>` | Join `SourceService.List` to one ledger load and `Ledger.Get(id)` lookups by source ID. Unqualified `ingest status` omits linted entries. |
| `ingest resume <id>`, `source impact <id>` | Call `IngestService.Resume` and `SourceService.Impact` for the selected source. Separate current citations from historical touches. |
| `issues list`, `issues show` | Reuse the `Issues` store and CLI field mappings. Link findings only by exact, kind-appropriate source or citing-page identifiers. |
| `review list`, `category proposals --status open`, `schema proposals --status open` | Follow [the MCP queue](../../../src/Wiki/Mcp/Tools/ReviewQueueTool.cs) using `ReviewService.List`, `CategoryService.ListProposals` and `SchemaService.List`. |

- [x] Count active sources once by current stage. Show retracted sources separately. Give active sources without a ledger entry an explicit **Unknown** bucket. Preserve unknown timestamps after reindex. Show unresolved touched IDs as IDs.
- [x] Compare fixture results with the commands above using `--json`. Assert that the four stage counts plus Unknown equal the active inventory and every count opens the corresponding rows.

### 2. Serve one vault from the binary

- [x] Register `serve` in `Program.cs` and [CommandCatalog](../../../src/Wiki/Cli/CommandCatalog.cs) as `CommandKind.Host`. Resolve the vault once at startup. Bind to loopback by default, print the URL, and support clean shutdown. Keep `wiki mcp` independent.
- [x] Use the existing ASP.NET Core dependency and embed HTML, CSS and JavaScript through `Wiki.csproj`. Use source-generated JSON compatible with native AOT. No frontend build service, database, external assets or background worker.
- [x] Provide three fixed GET routes. `/api/status` returns the inventory, counts, issue rows and review summaries. `/api/sources/{id}` returns source detail. `/api/reviews` returns the full queue with available diffs. Keep raw source bodies and full diffs out of routine polling. Accept only identifiers, with no arbitrary commands, vault paths or filesystem access.
- [x] Reuse the [CLI read boundary](../../../src/Wiki/Cli/VaultBoundary.cs) once per data request, extracting a shared entry point if needed. Retain recovery, shared locking and the read guard. Materialize the response under the lock and release it before sending bytes. Never hold a vault lock for the server lifetime.
- [x] Keep responses same-origin and disable data caching. Render vault text and diffs as text. Use RFC 9457 `application/problem+json` for HTTP errors. Document resolvable `type` links, stable `code` values and extensions in `docs/dashboard-http-errors.md`, including missing sources and temporary lock contention.

### 3. Implement the screen

- [x] Build Overview and Sources first. Use labelled buttons for stage counts, a compact table and an expandable detail panel. Make filters and row selection keyboard accessible. Keep status readable without colour.
- [x] Add Issues and Reviews using the existing records. No edit, approve, reject, retry, advance, lint or resolve controls. Refresh must never call `check_health` or run lint because those operations can change issue counts.
- [x] Refresh on open, manually and every 30 seconds while visible. Avoid overlapping requests. Refresh the selected detail with the list and discard obsolete responses. On failure retain the last successful data with a visible stale warning and retry control. Distinguish an initial load failure from an empty vault.

### 4. Verify and ship

- [x] Test HTTP responses, invalid IDs, unknown routes, unsupported methods and escaped content. Verify polling a healthy fixture leaves content, ledger, issues, reviews and audit history unchanged. Test interrupted-write recovery separately against ordinary CLI read behaviour.
- [x] With the server open, advance an ingest through the CLI. Verify the writer can proceed, the next refresh moves the row and a busy vault never appears empty.
- [x] Run `dotnet build LlmWiki.sln` and `dotnet test tests/Wiki.Tests/Wiki.Tests.csproj -c Release`. Publish a native binary for the host RID following [CONTRIBUTING](../../../CONTRIBUTING.md). Launch it outside the checkout and verify all assets load offline.
- [x] In the browser, check the mixed fixture and the empty vault at desktop and narrow widths. From Overview, identify unfinished work within ten seconds and reach a source's next requirement in one selection. Compare the rendered details with CLI output.
- [x] Append a lettered amendment to [the spec](../../spec.md) narrowing §2's web UI exclusion. Update [the architecture](../../architecture.md) and [README](../../../README.md) with startup, exposure, refresh and diagnostic limits.

## Release boundary

Ship when the four views pass the checks above. Keep the existing CLI and MCP contracts unchanged. Defer actions until actual usage identifies a repeated task. Any future action must use an existing CLI or MCP operation and preserve its validation, locking and audit behaviour. Richer failure diagnostics belong in the CLI first if the current evidence proves insufficient.
