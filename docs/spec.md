# LLM Wiki — Implementation Specification

**Status:** Draft v1.0 · **Date:** 2026-07-13
**Purpose:** Complete specification for a local, CLI-operated LLM Wiki based on Karpathy's LLM Wiki pattern (gist `karpathy/442a6bf555914893e9891c11519de94f`). This document is the input to Claude Code for implementation.

---

## 1. Overview

An LLM Wiki is a persistent, compounding knowledge base: a directory of interlinked markdown files that an LLM agent builds and maintains from immutable raw sources, and that a human browses in Obsidian. This implementation departs from the reference pattern in one fundamental way:

> **The LLM never touches the filesystem. Every mutation goes through a CLI (`wiki`) that enforces structure deterministically.**

The LLM does all semantic work — summarizing, synthesizing, deciding which pages a new source affects. The CLI does all bookkeeping — schema validation, ID assignment, index maintenance, logging, state tracking. The division exists because LLMs drift: they forget conventions, half-finish multi-file updates, and invent structure. The CLI makes those failure modes impossible or detectable.

### Roles

| Actor | Responsibilities |
|---|---|
| **Human** | Curates sources, approves reviews, owns the schema/config, edits categories, browses in Obsidian |
| **LLM agent** (Claude Code) | Reads sources and pages, authors all prose, decides page create-vs-update, proposes schema amendments |
| **CLI** | Validates and executes every mutation, maintains index/log/ledger/issues, runs lint, enforces the review gate |
| **Obsidian** | Read-only viewer (by convention): graph view, browsing, search for the human |

### One binary, many vaults

The same binary serves multiple independent vaults (e.g., one for work, one for personal use). All behavior that differs between contexts — source categories, review gate, conventions — is **data in the vault's config**, not code. Sync (OneDrive, Obsidian Sync, git, nothing) is the user's responsibility and out of scope.

---

## 2. Goals and non-goals

### Goals (v1)

1. Deterministic CLI covering the full lifecycle: init, source registration, ingest, page mutation, lint, review, retraction, schema amendment.
2. Resumable ingest via a state ledger — an interrupted session can be completed by a fresh session with zero context.
3. Dynamic, human-defined source categories per vault; fixed global page types.
4. Per-vault review gate (config flag) for human approval before pages become active.
5. Obsidian-compatible output: `[[wikilinks]]`, YAML frontmatter, plain markdown.
6. Machine-readable CLI output (`--json`) so the agent parses results instead of prose.
7. All derived state rebuildable from the markdown alone (`wiki reindex`).
8. A reflect loop: lint findings → tracked issues → human-approved amendments to the agent instructions file.

### Non-goals (v1)

- No MCP server (the agent shells out to the CLI).
- No embedded database; no vector or FTS search (agentic grep + index routing suffices; SQLite FTS5 is a v2 candidate).
- No git integration or transactional rollback — **forward repair only** (see §3).
- No filing of query answers back as wiki pages.
- No PDF/image/URL ingestion (markdown and plain text only). **Narrowed by amendment Y:** this rules out *ingestion* — nothing is ever fetched, archived, or stored from a URL. `wiki links check --external` probes liveness only, and is opt-in.
- No scheduled/hooked lint (manual command only).
- No sync, no multi-user concurrency, no web UI, no telemetry.

---

## 3. Design principles

1. **Filesystem is the source of truth.** Structural derived state (the ID map, page/index consistency, and the *structural* ledger state a source is in) must be reconstructible by scanning the vault. Derived state is a cache. **Exception (amendment A):** issue history (`first_seen`/`occurrences`/`last_seen`), the ledger `--touched` audit list, the last-lint timestamp, and review shadow copies are *historical* state that markdown does not contain. `wiki reindex` rebuilds the idmap byte-identically and recomputes structural ledger state; it merge-preserves history best-effort and never claims byte-identity for it (see Appendix B).
2. **The LLM writes prose, never files.** Page bodies enter the system only via CLI stdin/arguments. The CLI writes files.
3. **Forward repair, not rollback.** Multi-file operations are not atomic. Instead: every mutation is idempotent, the ledger records completed steps, `wiki ingest resume` finishes interrupted work, and lint detects any residual inconsistency. There is no undo. **One exception (amendment AU):** a single CLI step interrupted before it finished writing has no end state to repair forward to, so the next command rolls that step back to its journaled before-images and audits the rollback (amendment AI). Forward repair still governs everything above a single step: completed steps, ingest across commands and intent tools across steps are never undone.
4. **Humans own the schema.** Categories and instructions change only through human action (config edit or explicit approval of a proposal). The LLM may propose; it may never apply.
5. **Blocking validation at the write boundary; advisory validation at lint.** Malformed writes never land. Semantic decay (orphans, staleness) is detected, filed as issues, and repaired forward.
6. **Closed vocabulary for structure.** Page types, ledger states, issue kinds, and frontmatter keys are fixed enumerations. Only category names and page content are free.

---

## 4. Vault layout

```
my-vault/                        # also the Obsidian vault root
├── wiki.yaml                    # vault config (human-owned)
├── AGENTS.md                    # agent instructions: conventions + playbooks (§13)
├── PERSONA.md                   # optional: the owner's persona, written only by the CLI (amendment AC)
├── persona/
│   ├── changeset.md             # the pending persona changeset, rendered for reading; review is `wiki review` (amendment AH)
│   ├── interview-guide.md       # optional: the vault's own interview guide, overriding the shipped one (amendment AQ)
│   └── interviews/              # interview transcripts, append-only, not knowledge pages (amendment AQ)
├── raw/                         # immutable sources
│   ├── 01J9ZKM3....md           # source files, named by source ID
│   └── assets/                  # attachments (Obsidian attachment folder)
├── wiki/
│   ├── index.md                 # routing catalog (CLI-generated, §9)
│   ├── log.md                   # append-only operation log (CLI-generated)
│   ├── overview.md              # top-level synthesis (LLM-authored via CLI)
│   ├── summaries/               # one page per source
│   ├── entities/                # people, orgs, products, places…
│   └── concepts/                # topics, themes, cross-source synthesis
├── audit/                       # hash-chained audit log (amendment AE); path set by audit.path
│   ├── audit.log                # one sealed line per mutation, never rebuilt
│   ├── audit.000001.log.gz      # archived segments, rolled over at ~10 MB or re-anchored; never deleted (amendment AJ)
│   ├── audit.manifest.json      # archived segments in order, with the hash each one ends on
│   └── details/                 # large details, one file per SHA-256
└── .wiki/                       # derived state — NEVER synced-critical, always rebuildable
    ├── idmap.json               # id → relative path
    ├── ledger.json              # ingest state machine per source (§10)
    └── issues.json              # lint findings with lifecycle (§12)
```

Notes:
- `.wiki/` should be excluded from Obsidian indexing (dot-folder, automatic) and may be excluded from sync; `wiki reindex` regenerates it entirely.
- `raw/` files are never modified after registration. The CLI enforces this by refusing any write path under `raw/` except `wiki source add`.

---

## 5. Configuration — `wiki.yaml`

Human-edited (directly or via `wiki category` commands). Read by vault operations that need configuration; validated on read, with hard failure and a precise error on any violation. Standalone `--version` never reads it (amendment AA).

```yaml
version: 1
name: "work"                     # vault display name
review_gate: true                # pages land as pending-review when true
categories:                      # source categories — fully user-defined
  - id: meeting-transcript
    description: "Customer meeting transcripts"
  - id: article
    description: "Web articles and blog posts"
  - id: paper
    description: "Research papers and reports"
  - id: note
    description: "My own notes"
    persona-source: true         # optional (default false): the owner endorses what lands here (amendment AB)
lint:
  staleness_days: 90             # advisory: summaries older than this with newer related sources
  max_page_lines: 400            # advisory: pages larger than this flagged for splitting
  content_loss_percent: 25       # optional (default 25): a full-body update dropping this share of a page's references files a content-loss issue
audit:                           # optional block (amendment AE)
  path: "audit/audit.log"        # audit log location, vault-relative or absolute; never inside .wiki/
  rotate_bytes: 10485760         # optional (default ~10 MB): live log size at which it rolls into a compressed segment (amendment AJ)
```

Rules:
- `categories[].id`: lowercase kebab-case, unique. Referenced by every source.
- `categories[].persona-source`: optional, `true` or `false` (default `false`). Any other value, or any other key on a category, is a config error. Marks the category's sources as endorsed by the owner; see amendment AB.
- Removing a category that sources still reference is a blocking config error, enforced on every config load (amendment N). `wiki category …` is exempt so the human can repair the config with the CLI rather than by hand.
- Adding categories: `wiki category add <id> --description "…"` or direct file edit. **The CLI never adds categories on its own; there is no code path by which ingest creates one.** An unknown category on `wiki source add` is a blocking error instructing the human to add it first.

---

## 6. Identity model

- **ID:** every source and page gets a ULID at creation, stored in frontmatter as `id`. IDs are permanent and are what all provenance and CLI references use.
- **Filename:** human-readable slug (`entities/contoso.md`), the handle Obsidian and `[[wikilinks]]` resolve against.
- **ID map:** `.wiki/idmap.json` maps id → path; rebuilt by `wiki reindex` from frontmatter scans.
- **Renames:** `wiki page rename <id> <new-name>` moves the file and rewrites all inbound `[[wikilinks]]`. If the human renames in Obsidian directly, the next `wiki lint` detects the path/idmap mismatch via the frontmatter ID, repairs the idmap, and files an issue listing any now-broken inbound links (repairable via `wiki lint --fix-links`).
- **Wikilinks:** `[[filename]]` or `[[filename|display]]` only. Standard markdown links are allowed for external URLs only.

---

## 7. Page types (fixed, global)

The page type set is **closed**. Lint rules, ingest workflow, and the new-page-vs-edit heuristic are all defined in terms of these types. New types require a new version of this spec, not configuration.

| Type | Directory | Purpose | Created during |
|---|---|---|---|
| `source` | `raw/` | Immutable raw material + registration metadata | `wiki source add` |
| `summary` | `wiki/summaries/` | One per source: key takeaways, claims, references | Ingest step 2 |
| `entity` | `wiki/entities/` | A distinct nameable thing (person, org, product, project, place) referenced from elsewhere | Ingest step 3 |
| `concept` | `wiki/concepts/` | A topic/theme synthesized across sources; carries the evolving thesis | Ingest step 3 |
| `overview` | `wiki/overview.md` | Singleton top-level synthesis | Ingest step 4 (updated) |

Heuristic the agent instructions encode (from production experience in the gist thread): **new page** when it is a distinct entity/concept you would link to from elsewhere; **edit in place** when it is an attribute or update of an existing one.

### Frontmatter schemas

Common (all wiki pages):

```yaml
id: 01J9ZKM3E8W1R2X3Y4Z5A6B7C8   # ULID, CLI-assigned, immutable
type: entity                      # enum: summary | entity | concept | overview
title: "Contoso"
status: active                    # enum: active | pending-review | needs-review | archived
created: 2026-07-13
updated: 2026-07-13               # CLI-maintained on every write
summary: "One-line routing description"  # REQUIRED; supplied via --summary; feeds index.md (§9)
sources: [01J9ZKM1..., 01J9ZKM2...]  # source IDs this page cites — provenance backbone
tags: []                          # optional, free-form, for Obsidian/Dataview
persona: candidate                # CLI-set, present only when every source the page cites is in a persona-source category (amendments AB, AV)
```

Source files (`raw/`):

```yaml
id: 01J9ZKM1...
type: source
title: "Contoso platform review — meeting 2026-07-10"
category: meeting-transcript      # must exist in wiki.yaml
added: 2026-07-13
sha256: "…"                       # content hash at registration (integrity + dedup)
origin: "manual"                  # free-text provenance note (URL, 'clipper', 'manual', …)
status: active                    # active | retracted
```

Blocking validation (§11) rejects any write whose frontmatter deviates from these schemas.

### `status` semantics

- `active` — normal.
- `pending-review` — written under a review gate; excluded from orphan lint; listed by `wiki review list`; the agent must not cite pending pages when answering queries (encoded in AGENTS.md).
- `needs-review` — flagged by retraction cascade or lint; content may be stale/unsupported.
- `archived` — kept for history; excluded from index and lint.

---

## 8. CLI specification

### Binary and global conventions

- Binary name: `wiki`. Vault resolution: `--vault <path>` flag, else `WIKI_VAULT` env var, else walk up from CWD looking for `wiki.yaml`. **All three branches require a `wiki.yaml` at the resolved root** (amendment M) — an explicit path that isn't a vault is an error, never an empty vault.
- **`--json` on vault operations** emits a stable, versioned JSON envelope: `{"ok": bool, "data": …, "errors": [{"code": "…", "message": "…", "path": "…"}]}`. This is the primary agent interface; human-facing output uses Spectre.Console rendering — **on the failure path as well as the success path** (amendment P). Exit codes are identical in both modes. Standalone `wiki --version` takes no other flags and returns plain-text executable metadata (amendment AA).
- Exit codes: `0` success · `1` blocking validation failure (input rejected, nothing written) · `2` environment/IO error · `3` state conflict (e.g., resuming a ledger step already done — safe, idempotent no-op reported) · `4` a measurement came in under an explicitly requested threshold (`wiki eval --fail-under` only, amendment W — never produced by any other command) · `5` the vault is busy (`vault-busy`): the vault lock could not be taken within the lock timeout, nothing was read or written, retry (amendment AD) · `6` the audit log's chain is broken (`audit-chain-broken`): the write was refused and nothing was changed; retrying cannot help until `wiki audit reanchor` (amendment AJ).
- **Vault lock** (amendment AD): every command runs inside one vault-wide lock held through an OS file handle on `.wiki/lock`. Readers share it; a mutating command holds it exclusively for its whole step. A command waits for a busy vault up to the lock timeout — `--lock-timeout <seconds>`, else `WIKI_LOCK_TIMEOUT`, else 10 s — then fails with `vault-busy`, exit 5. The timeout bounds the wait only; it never cancels a step already running.
- **Write recovery** (amendment AI): a mutating command journals each file's before-image in `.wiki/journal` before changing it and reports success only once its changes and its audit line are durable. The next command recovers an interrupted write first — finishing one that had completed its writes (its audit line included), rolling back one that had not (audited as `recover`) — or, when it cannot tell, refuses every write with `repair-needed` (exit 2) while reads keep working.
- Page bodies always arrive via **stdin** (`--stdin`) or `--body-file <path>`; never as shell arguments (quoting/size hazards).
- Every mutating command appends one line to `wiki/log.md` in the format `## [2026-07-13T14:02:11Z] <op> | <subject> | <one-line detail>` (grep-parseable, per the gist).

### Command reference

```
wiki init <path> [--name X] [--review-gate]     Scaffold vault: wiki.yaml, AGENTS.md template, dirs, empty index/log
wiki reindex                                    Rebuild .wiki/* entirely from markdown scan

# Config
wiki category add <id> --description "…"        Human-only; blocking error if id exists
wiki category list
wiki category propose <id> --description "…"    Agent-proposable (amendment U): records a proposal citing the
                [--rationale "…"] [--sources …]  source ids that fit no existing category. Never writes wiki.yaml.
wiki category proposals [--status …]
wiki category approve <proposal-id>             Human applies it; performs the equivalent `category add`
wiki category reject <proposal-id> [--note "…"]
wiki category withdraw <proposal-id> --reason "…" The proposer takes it back; wiki.yaml untouched (amendment AX)

# Sources
wiki source add <file> --category <id> --title "…" [--origin "…"]
                                                Copies file into raw/ named by new ULID, writes frontmatter,
                                                computes sha256 (dedup: identical hash → error listing existing id),
                                                registers ledger entry in state `registered`
wiki source scan <dir> --category <id> [--dry-run]
                                                Bulk registration of an inbox directory (amendment T): registers
                                                every not-yet-registered file, recursively, one category per inbox.
                                                Idempotent (content hash dedup); per-file outcomes reported in the
                                                envelope; one rejected file never aborts the batch.
wiki source list [--status …] [--category …]
wiki source show <id>
wiki source impact <id>                         All pages whose `sources` include <id>
wiki source retract <id> [--reason "…"]         §14 cascade

# Ingest (§10)
wiki ingest status [<source-id>]                Ledger state; without args: everything not `linted` (i.e. all incomplete ingests — amendment G)
wiki ingest advance <source-id> --to <state>    CLI validates preconditions before recording transition
wiki ingest resume <source-id>                  Prints exactly what remains (states + expected artifacts), --json

# Pages
wiki page upsert --type <t> --title "…" [--id <id>] [--sources id1,id2] [--tags …] --stdin
                                                Create (no --id) or full-body update (--id). All blocking
                                                validation (§11) runs before write. Updates index.md + idmap.
wiki page show <id|name> [--frontmatter-only]
wiki page list [--type …] [--status …] [--orphans]
wiki page rename <id> <new-slug>                Moves file, rewrites inbound wikilinks
wiki page set-status <id> <status>              Gate/lint workflows use this internally; exposed for repair
wiki page backlinks <id|name>                   Inbound links — the agent's graph-navigation primitive

# Retrieval support (deterministic map-first navigation, §13)
wiki search <terms> [--type …] [--limit N]      Plain-text/regex search over frontmatter + bodies of BOTH wiki
                [--regex] [--kind page|source]   pages and raw/ sources (amendment O); returns kind, id, path,
                                                title, matching line — never full bodies. The result reports
                                                `truncated` when --limit cut the scan short.
wiki index show [--type …]                      Emit index.md entries as JSON (routing without file read)

# Lint & issues (§12)
wiki lint [--fix-links]                         Run all advisory checks; file/refresh issues; print report
wiki links check [--external] [--timeout <ms>]   External URL liveness (amendment Y). Offline INVENTORY by
                 [--concurrency <n>]              default; --external opts into the network. Files
                                                 broken-external-link issues for definitive failures only.
                                                 Never part of lint, never a precondition, never blocks a write.
wiki audit next                                 Faithfulness auditing (amendment X): CLI deterministically
wiki audit record <page-id> --verdict …          selects a page + its cited source ids; the AGENT judges,
                --note "…"                       cold and adversarially; the CLI records. `unsupported`
wiki audit list [--verdict …]                    files an issue. No model in the binary. Never in lint.
wiki audit [--deep]                             Integrity report (amendment AE): the audit log's live-segment
                                                hash chain and page faithfulness, as two separate sections.
                                                --deep also verifies every archived segment (amendment AJ).
wiki audit reanchor --reason "…"                Restores writes after audit-chain-broken (amendment AJ):
                                                archives the broken live log, records the reason.
wiki eval [--k N] [--fail-under N]              Golden-question retrieval scoring (recall@k) against the
                                                human-owned eval.yaml (amendment W). NEVER part of lint.
                                                Exits 0 when reporting; exits 4 only under --fail-under.
wiki issues list [--kind …] [--status open]
wiki issues show <issue-id>
wiki issues resolve <issue-id> [--note "…"]

# Review gate (§9)
wiki review list
wiki review approve <page-id>                   pending-review → active
wiki review reject <page-id> [--note "…"]       pending-review → archived; files an issue for the agent
                                                Both also take the pending persona changeset's id: approve writes
                                                PERSONA.md, reject requires --note (amendment AH)
wiki review withdraw <changeset-id> --reason "…" The proposer takes the pending persona changeset back (amendment AX)

# Reflect loop (§13)
wiki schema propose --section "<heading>" --stdin Full-section replacement (amendment C): LLM submits the new full
                                                text of one AGENTS.md section (identified by its heading); stored as proposal.
                                                No unified-diff engine — the CLI swaps the named section verbatim on approve.
wiki schema proposals
wiki schema approve <proposal-id>               Human applies the diff; logs amendment
wiki schema reject <proposal-id> [--note "…"]
wiki schema withdraw <proposal-id> --reason "…"  The proposer takes it back; AGENTS.md untouched (amendment AX)

# Persona (amendment AC)
wiki persona read                               PERSONA.md as four line arrays (values, principles, toneOfVoice,
                                                boundaries) plus its frontmatter. No PERSONA.md is an empty
                                                persona (exists: false), not an error. Never writes.
wiki persona distill                            Read side of a distillation pass (amendment AH): candidate pages
                                                (persona: candidate), the current persona, the pending changeset,
                                                and the stale lines to re-check (`recheck`, amendment AN), and
                                                candidate interview transcripts (`transcripts`, amendment AQ).
wiki persona propose --stdin|--body-file <p>    One changeset as JSON (amendment AH): validated against persona
                                                lint and the evidence rules, queued for `wiki review`, superseding
                                                any pending one; clears the candidate flags the pass considered.
                                                With WIKI_PERSONA_AUTO_ACCEPT on, a valid changeset is accepted
                                                at once instead of queued (amendment AM).
wiki persona interview guide                    The interview guide: persona/interview-guide.md when present, else
                                                the shipped one, with its version (amendment AQ). Never writes.
wiki persona interview record --section <s> [--question "…"] [--answer "…"|--stdin|--body-file <p>] [--transcript <id>]
                                                Append one answer word for word to an interview transcript; without
                                                --transcript start a new one and return its id (amendment AQ).

# MCP server (Appendix I)
wiki mcp [--exclude-tools <tool,...>]           Serve this vault to MCP clients over stdio (JSON-RPC on stdin/stdout).
                                                --exclude-tools (else WIKI_MCP_EXCLUDE_TOOLS) removes tools from
                                                this instance; default: every tool is exposed (amendment AG).
                                                The global --lock-timeout given to `wiki mcp` is validated at
                                                startup and applied to every CLI step the server runs; absent,
                                                each step uses WIKI_LOCK_TIMEOUT, then 10 s
    [--inbox-root <dir>] [--max-upload-bytes <n>] --inbox-root (else WIKI_MCP_INBOX_ROOT): where ingest_source lands
                                                uploads, outside the vault; --max-upload-bytes (else
                                                WIKI_MCP_MAX_UPLOAD_BYTES, default 10485760) caps one upload (AP)
    [--http [--listen <url>] [--token <t>]      --http: streamable HTTP (stateless, endpoint /mcp) instead of stdio, until
     [--allowed-hosts <host,...>]]              stopped. --listen (else WIKI_MCP_LISTEN, default http://127.0.0.1:8765);
                                                --token (else WIKI_MCP_TOKEN): optional bearer token; --allowed-hosts
                                                (else WIKI_MCP_ALLOWED_HOSTS, default loopback). Rejections are
                                                problem+json, see docs/mcp-http-errors.md (AS). The HTTP
                                                server must run under a supervisor that restarts it (BB)
    [--max-concurrent-calls <n>]                At most n tool calls run at once; further calls wait (else
                                                WIKI_MCP_MAX_CONCURRENT_CALLS, default 16) (BA)
```

---

## 9. Index and log

- **`wiki/index.md`** is CLI-generated on every page mutation (never hand- or LLM-edited; a lint check verifies it matches reality). Format: grouped by page type, one line per page: `- [[slug]] — <title> — <one-line description> (sources: N)`. The one-line description is supplied by the LLM at `page upsert` time via `--summary "…"` (add this flag to upsert; it is stored in frontmatter as `summary` and is **required** — blocking — because the index is only useful if every entry routes).
- **`wiki/log.md`** is append-only, CLI-written, grep-parseable (format in §8). It is an audit narrative, not recovery state — recovery state is the ledger.

The index is a **routing file**: the agent reads it (or `wiki index show`) to pick candidate pages, then reads at most ~10 page bodies. This rule lives in AGENTS.md (§13). `pending-review` pages **are** listed in the index (so the agent can route to and revise them) but carry their `status` in the entry; AGENTS.md forbids *citing* them in query answers.

---

## 10. Ingest workflow and state ledger

Ingest is a state machine per source, recorded in `.wiki/ledger.json`. States are a closed enum; the CLI validates preconditions on every transition.

```
registered ──▶ summarized ──▶ integrated ──▶ linted
```

| State | Meaning | Precondition checked by CLI on advance |
|---|---|---|
| `registered` | Source in `raw/`, frontmatter valid | (entry state) |
| `summarized` | Summary page exists | A `summary` page with this source in `sources` exists |
| `integrated` | Entity/concept pages updated, index current | Agent supplies `--touched id1,id2,…` (may be empty; recorded in ledger for audit); index verified consistent |
| `linted` | Post-ingest lint ran clean or issues filed | A lint run newer than the `integrated` timestamp exists. The last-lint timestamp is stored in `.wiki/lint.json` (written by every `wiki lint`); the ledger records the `integrated` timestamp for comparison. Where the ledger holds **no** `integrated` timestamp — a reindex-derived entry, which never witnessed the transition (amendment A) — any recorded lint run satisfies it (amendment Z). |

The canonical agent flow (encoded in AGENTS.md, enforced by ledger preconditions):

1. Human: `wiki source add …` → `registered`.
2. Agent reads the source (`wiki source show`, then reads the raw file — reading is unrestricted; only writing is mediated).
3. Agent writes summary: `wiki page upsert --type summary --sources <src-id> --stdin` → `wiki ingest advance <src> --to summarized`.
4. Agent consults `wiki index show` + `wiki search` to find affected entities/concepts, upserts each (bodies via stdin, `--sources` extended with the new source ID), creating new pages per the heuristic in §7 → `wiki ingest advance <src> --to integrated --touched …`.
5. Agent updates `overview.md` if warranted, then runs `wiki lint` → `linted`.

**Resume guarantee:** a fresh session with zero conversation context runs `wiki ingest status`, sees e.g. `01J9… : summarized`, runs `wiki ingest resume 01J9…`, and receives a machine-readable description of remaining steps. This — not format validation — is the primary defense against the LLM losing track.

---

## 11. Validation: blocking vs advisory

### Blocking (write rejected, exit 1, nothing lands)

1. Frontmatter schema violation (missing/unknown keys, bad enum values, malformed ULID).
2. Unknown `category` on source add.
3. Unknown source ID in a page's `sources` list.
4. `[[wikilink]]` in a submitted body whose target resolves to no existing page **and** is not among pages created in the same upsert batch → error lists each dangling link. (The agent may pass `--allow-dangling` to permit forward references; these are then filed automatically as `dangling-link` issues rather than silently ignored — **filed by the upsert itself, at write time, not deferred to the next lint** (amendment L). The upsert's `danglingFiled` envelope field names the targets actually filed.)
5. Any write path under `raw/` other than via `source add`; any edit to `index.md`/`log.md` other than by the CLI itself.
6. Duplicate source content hash; duplicate page title within a type (case-insensitive) without explicit `--id` (i.e., accidental near-duplicate creation).
7. Missing `--summary` on page creation.
8. Ledger transition whose precondition fails.

### Advisory (lint findings → issues)

| Kind | Check |
|---|---|
| `orphan` | Page (status `active`) with zero inbound wikilinks |
| `dangling-link` | Wikilink target missing (from `--allow-dangling` or Obsidian-side edits) |
| `stale` | Summary older than `staleness_days` with newer sources touching the same entities/concepts |
| `coverage-gap` | Term appearing in ≥3 pages' bodies as a wikilink-less proper mention with no page of its own (heuristic; agent refines candidates) |
| `index-drift` | index.md entry set ≠ actual page set (auto-fixed, but filed so drift cause is investigated) |
| `oversize` | Page exceeds `max_page_lines` (candidate for split/compression) |
| `rename-drift` | idmap path mismatch (Obsidian-side rename) |
| `needs-review-backlog` | Pages in `needs-review` older than 14 days |
| `pending-backlog` | Pages in `pending-review` older than 14 days |
| `missing-tags` | Active, source-backed summary/entity/concept page has an empty tag set |
| `persona-frontmatter` | **Error.** PERSONA.md frontmatter missing, or not exactly `schema_version` (`1`), `last_distilled` (yyyy-MM-dd) and a non-empty `audit_entry` (amendment AC) |
| `persona-sections` | **Error.** PERSONA.md sections missing, duplicated, unknown, out of order, or content outside them |
| `persona-link` | **Error.** Any link in PERSONA.md: wikilink, markdown link or image, autolink, bare URL |
| `persona-id` | **Error.** An id in a PERSONA.md entry: a ULID, a hex run of 16 or more (a hash), or a vault path to a `.md` file. Ordinary prose never matches (amendment AZ) |
| `persona-entry-length` | **Error.** A persona entry over 200 characters |
| `persona-section-cap` | **Error.** Values over 10 lines, Principles over 15, Boundaries over 10 |
| `persona-tone-length` | Warning. Tone of voice past 600 words |
| `persona-evidence` | **Error.** A persona line whose recorded evidence (the audit log's `ledger` for the accept whose audit line `audit_entry` names, amendment AY) is fewer than two endorsed pages and no owner-stated text, or a tone-of-voice line not resting on owner-stated text (amendment AH) |
| `persona-stale-evidence` | Warning. One per persona line (subject `PERSONA.md#<section>: <line>`) whose recorded evidence no longer holds: an evidence page whose body hash differs from the recorded one, a page that is gone, or a page that is no longer an endorsed note (a cited source outside the persona-source categories, amendment AV); an owner-stated answer that was edited, removed or retracted with its transcript (amendment AQ). The open issue is the line's re-check proposal (no changeset is generated; `persona distill` lists it under `recheck`); lint resolves it itself once the line is no longer stale, the one issue kind lint closes on its own (amendments AN, AW) |

Every kind above except the `persona-*` errors reports as severity `warning` in the lint report's per-kind counts; lint exits 0 regardless (amendment AC).

Lint never edits page content. `--fix-links` repairs only mechanical link targets after renames. Everything else is filed as an issue for the agent/human.

---

## 12. Issues

`.wiki/issues.json`; each issue: `{id, kind, subject(page/source id), detail, first_seen, last_seen, occurrences, status: open|resolved}`. Re-running lint refreshes `last_seen`/`occurrences` on persisting findings instead of duplicating them. **`occurrences` is the reflect-loop signal**: a finding that survives multiple lints indicates an instructions deficiency, not a one-off mistake. Issues are resolved by hand (`wiki issues resolve`), with one exception: lint resolves a `persona-stale-evidence` issue itself once its line is no longer stale (amendments AN, AW).

---

## 13. Agent instructions file and the reflect loop (`AGENTS.md`)

`AGENTS.md` at vault root is loaded by the agent at session start. It is the system's **only learning surface** — the operational memory that compounds. `wiki init` scaffolds it with two mandated sections:

### Section 1 — Conventions
Page-type definitions and the new-vs-edit heuristic, prose style, linking rules (every entity mention in a body should be a wikilink on first occurrence), what belongs in overview.md, vault-specific domain guidance (human-authored).

### Section 2 — Playbooks (the meta-learning target)
Explicit procedures for *how the agent operates*, including at minimum:

- **Retrieval playbook:** never scan page bodies to discover relevance. Route via `wiki index show` / `wiki search` / `wiki page backlinks`, select ≤10 candidates, then read only those bodies. Never cite `pending-review` pages in answers.
- **Tool-selection rules:** which CLI command for which intent (a table); always parse `--json`; on exit 1, read `errors[].code` and correct the input — never retry blind; on session start with pending work, run `wiki ingest status` first.
- **Ingest playbook:** the §10 sequence, verbatim.

### The reflect loop

1. `wiki lint` runs; issues accumulate `occurrences`.
2. When the human (or the agent, during a session) observes recurring issue kinds or operational flailing, the agent drafts an amendment: `wiki schema propose --section "<heading>" --stdin` with the full replacement text for that one AGENTS.md section, plus a rationale referencing issue IDs. (Full-section replacement, not a unified diff — deterministic to apply, no patch engine.)
3. Human reviews: `wiki schema approve|reject <id>`. Approved diffs are applied by the CLI and logged.

The LLM can propose changes to its own conventions *and* to its own playbooks (retrieval strategy, tool usage) — that is the meta-learning you asked for — but the human always applies. **Explicit v1 limitation:** there is no automated measurement of retrieval or answer quality; the loop's trigger is recurring lint evidence plus human judgment. Automated eval traces are a v2 investigation.

---

## 14. Source retraction

`wiki source retract <id> --reason "…"`:

1. Source frontmatter: `status: retracted` (+ reason, timestamp). The raw file is **not deleted** by default; `--purge` deletes the file after step 3 (for the compliance/deletion-request case) while retaining the metadata stub.
2. The source's summary page → `status: archived`.
3. Every other page whose `sources` include the ID → `status: needs-review`, and a `retraction` issue is filed per page with the reason.
4. Index regenerated; log entry written.

The agent then works through `wiki issues list --kind retraction`: for each page, rewrite the body removing claims that rested on the retracted source (readable in the archived summary), drop the source ID from `sources`, upsert, and restore `status: active` via review flow if the gate is on. Deletion is thus a tracked repair job, not archaeology.

---

## 15. Review gate

When `review_gate: true`:

- Every `page upsert` (create or update) lands with `status: pending-review`. For updates, the CLI writes the new body to the page but preserves the **last reviewed** body under `.wiki/review/<page-id>.prev.md` so `wiki review list` can show a diff; `reject` restores it. The shadow is written only when none exists, so a run of consecutive un-reviewed updates keeps pointing at the last body a human actually signed off on (amendment K). (This is the one place the CLI keeps a shadow copy; it is derived state, cleared on approve/reject.)
- `reject` on an update restores the shadow body **and the status the page held before the gate captured it**, not an unconditional `active` (amendment K) — rejecting an edit to a `needs-review` page must not silently clear its needs-review flag.
- `wiki review list` shows pending pages with diffs; `approve` activates, `reject` restores/archives and files an issue.
- Lint excludes `pending-review` from orphan checks; AGENTS.md forbids citing them.

When `false`, pages land `active` directly. The flag can be flipped at any time; it affects only future writes.

---

## 16. Implementation notes (.NET)

- **Target:** `net8.0;net9.0;net10.0` (the IL `dotnet tool` channel serves all three; the released binaries are built from the newest), `PublishAot=true`, single-file, self-contained. Build matrix: `win-x64`, `linux-x64`, `osx-x64`, `osx-arm64`, `linux-arm64`.
- **CLI framework:** Spectre.Console for rendering (tables, trees, diff display). For command parsing, verify **Spectre.Console.Cli** AOT/trimming compatibility at implementation time — it historically relies on reflection for command binding; if warnings persist, use `System.CommandLine` for parsing and Spectre.Console purely for output. Do not fight the trimmer.
- **YAML:** frontmatter schemas here are small and closed — prefer a hand-rolled or minimal mapping over reflection-based YamlDotNet defaults (AOT hazard). If YamlDotNet is used, use its static/source-generated context.
- **Markdown:** Markdig for parsing (wikilink extraction via a custom inline parser or regex over the raw text — wikilinks are simple enough that regex `\[\[([^\]|]+)(\|[^\]]+)?\]\]` on non-code-fence lines is acceptable and avoids AST complexity).
- **JSON:** `System.Text.Json` with source-generated contexts (AOT requirement).
- **IDs:** ULID (e.g., the `Ulid` NuGet package or a 30-line implementation to stay dependency-light).
- **File writes:** write-temp-then-rename within the same directory for every file the CLI produces (crash safety per file; cross-file atomicity is explicitly not provided — see §3).
- **Paths:** treat vault paths as case-sensitive internally; normalize to forward slashes in idmap; be deliberate about OneDrive/NTFS vs ext4 vs APFS casing when checking duplicates.
- **Testing:** golden-file tests for every command's `--json` output; an end-to-end test that scripts the full lifecycle (init → add → ingest all states → lint → retract → repair) against a temp vault; property test that `wiki reindex` from markdown reproduces the **idmap** byte-identically and the **structural ledger state** exactly (per-source registered/summarized/integrated derived from page scans). History (issue occurrences, ledger `--touched` audit, last-lint timestamp) is explicitly **out** of the byte-identity property — reindex merge-preserves it (amendment A).

### Suggested milestones for Claude Code

1. **M1 — Skeleton:** `init`, `reindex`, config load/validation, frontmatter parse/validate, `page upsert/show/list`, blocking validation, index + log generation. *(The wiki is usable manually.)*
2. **M2 — Lifecycle:** sources, ledger (`ingest status/advance/resume`), search, backlinks, rename.
3. **M3 — Health:** lint + issues, review gate, retraction cascade.
4. **M4 — Reflect:** schema proposals, AGENTS.md template finalized, end-to-end test with a real Claude Code session against a demo vault.

---

## 17. v2 candidates (explicitly deferred)

SQLite FTS5 hybrid search (`.wiki/search.db`, rebuildable) · MCP server wrapping the CLI · PDF/URL/image ingestion · scheduled lint (CI or timer) · query-answer filing as a distinct page type · retrieval-quality traces/evals to feed the reflect loop · multi-vault cross-linking.

---

## Appendix A — AGENTS.md template (scaffolded by `wiki init`)

The authoritative copy lives at `src/Wiki/Templates/agents-md.txt` (embedded resource); this reproduces it. The **Tool selection** table and the fully-written **Ingest** playbook are mandatory per §13 — an earlier draft left Ingest as the placeholder `(§10 sequence of the spec, verbatim.)`, which shipped an empty playbook into every scaffolded vault.

```markdown
# Wiki Agent Instructions
You maintain this wiki exclusively through the `wiki` CLI. You never create,
edit, move, or delete files in this vault directly. For vault operations, pass --vault <path> and --json and
parse the result. On exit code 1, read errors[].code, fix your input, retry once.

The standalone `wiki --version` check is executable metadata, not a vault
operation. Invoke the explicit executable path with `--version` only; check its
exit status is 0 and its plain-text version is non-empty. It needs no vault,
configuration, or policy approval. Do not append --vault or --json, parse an
envelope, or request a schema amendment. It does not read, initialize, validate,
or mutate a vault or inbox queue.

## Conventions
- Page types: summary (one per source), entity (nameable thing), concept
  (cross-source theme), overview (singleton).
- New page vs edit: NEW when it's a distinct entity/concept other pages would
  link to; EDIT when it's an attribute or update of an existing one.
- First mention of any entity in a body must be a [[wikilink]].
- Keep pages under 400 lines; propose splits via lint issues.
- Never cite pages with status pending-review.

## Playbooks

### Session start
1. `wiki ingest status` — finish interrupted work before anything else.
2. `wiki issues list --status open` — know the outstanding repairs.

### Retrieval (answering questions)
1. `wiki index show --json` and/or `wiki search <terms>` to route.
2. Select at most 10 candidate pages.
3. Read only those bodies.
Never scan bodies to discover relevance.

### Tool selection
| Intent | Command |
|---|---|
| What work is unfinished? | `wiki ingest status` |
| What do I do next for this source? | `wiki ingest resume <source-id>` |
| Route to candidate pages | `wiki index show [--type <t>]` |
| Find a term across the vault | `wiki search <terms> [--kind page\|source] [--regex]` |
| What links here? | `wiki page backlinks <id\|name>` |
| Read one page | `wiki page show <id\|name> [--frontmatter-only]` |
| Read a raw source | `wiki source show <id>` |
| Which pages cite this source? | `wiki source impact <id>` |
| Write or replace a page body | `wiki page upsert --type <t> --title "…" [--id <id>] --summary "…" --sources <ids> --stdin` |
| Record ingest progress | `wiki ingest advance <source-id> --to <state> [--touched <ids>]` |
| Check vault health | `wiki lint` |
| See outstanding repairs | `wiki issues list --status open [--kind <k>]` |
| Close a repair | `wiki issues resolve <issue-id> --note "…"` |
| Amend these instructions | `wiki schema propose --section "<heading>" --stdin` |

For vault operations, pass `--vault <path>` and `--json`. Exit codes: 0 success · 1 your input was rejected — read
`errors[].code`, correct it, retry once, never retry blind · 2 environment/IO
problem, do not retry (`repair-needed`: an interrupted write needs a human; stop
writing and report it) · 3 state conflict, the world is already how you asked,
treat as a no-op and move on · 5 `vault-busy`, another wiki command holds the
vault and nothing was changed: retry the same command shortly · 6
`audit-chain-broken`, the audit log was altered and every write is refused:
run `wiki audit`, then `wiki audit reanchor --reason "…"` once the cause is
understood.

### Ingest
1. The human registers the source:
   `wiki source add <file> --category <id> --title "…"` → state `registered`.
2. Read it: `wiki source show <source-id>` (reading is unrestricted; only
   writing is mediated).
3. Write the summary page, then record the step:
   `wiki page upsert --type summary --title "…" --summary "…" --sources <source-id> --stdin`
   `wiki ingest advance <source-id> --to summarized`
4. Find the entities/concepts this source affects via `wiki index show` and
   `wiki search`; upsert each one — new page or edit per the heuristic above —
   extending `--sources` with the new source id. Then:
   `wiki ingest advance <source-id> --to integrated --touched <id1,id2,…>`
5. Update `overview.md` if the source changes the top-level picture, then:
   `wiki lint`
   `wiki ingest advance <source-id> --to linted`

Never skip a state: transitions advance one step at a time and each is
precondition-checked. If you lose the thread mid-ingest, `wiki ingest resume
<source-id>` reports exactly what remains.

### Reflect
If an issue kind recurs across lints, draft the new full text for the relevant
AGENTS.md section and submit via `wiki schema propose --section "<heading>" --stdin`
with rationale citing issue IDs. Never edit this file directly.
```

---

## Appendix B — Validation amendments (2026-07-13)

Resolved during a spec-validation pass before implementation. These override the original text where they conflict.

- **A. Reindex scope relaxed.** Byte-identical reindex applies to the idmap and to *structural* ledger state (the state each source is in, derivable from page scans) only. Issue history (`first_seen`/`occurrences`/`last_seen`), the ledger `--touched` audit list, the last-lint timestamp (`.wiki/lint.json`), and review shadow copies are *historical* state markdown does not contain; reindex merge-preserves them best-effort and makes no byte-identity claim. §3, §16 updated.
- **B. `summary` frontmatter key added.** §9's required `--summary` stores frontmatter key `summary`; it is now part of the §7 common schema (previously omitted, which would have made the closed-vocabulary validator reject every page write).
- **C. Schema proposals are full-section replacements, not unified diffs.** `wiki schema propose --section "<heading>" --stdin` submits the new full text of one named AGENTS.md section; the CLI swaps that section verbatim on approve. No patch/diff engine (AOT + cross-platform hazard). §8, §13 updated.
- **D. Last-lint timestamp home.** Stored in `.wiki/lint.json`, written by every `wiki lint`; the `linted` ledger precondition compares it against the ledger's `integrated` timestamp. §10 updated.
- **E. Pending-review pages are indexed.** They appear in `index.md`/`wiki index show` with their `status` so the agent can route to and revise them; AGENTS.md still forbids *citing* them in answers. §9 updated.
- **F. Fuzzy lints stay dumb in v1.** `coverage-gap`, `stale`, and `oversize` use deliberately simple deterministic heuristics (capitalized multi-word token frequency; timestamp + shared-source comparison; line count). No NLP. Refinement is a v2 candidate.
- **G. `ingest status` (no args) lists everything not `linted`.** The §8 table originally said "not `integrated`", but a source at `integrated` still needs a lint pass to finish; showing only non-`integrated` sources would hide that outstanding work. "Not `linted`" = all incomplete ingests, which is what the resume/status guarantee is for.
- **J. `linted` precondition is "lint ran at-or-after integration", not strictly after.** §10's `linted` row says "A lint run newer than the `integrated` timestamp exists". Timestamps are second-granularity, and the canonical agent flow is integrate-then-lint back-to-back — so an integrate and a lint landing in the same wall-clock second (realistic when an agent scripts commands) would fail a strict `lastRun > integratedAt` check even though the lint genuinely ran after integration, and would keep failing for up to a second with no hint why. So the precondition rejects only `lastRun < integratedAt` (i.e. accepts `lastRun >= integratedAt`). Worst case (a lint in the same second but fractionally before the integrate) is negligible and self-corrects on the next lint.
- **I. Retraction cascade skips `archived` citing pages; already-retracted is a state conflict.** §14 step 3 says "every other page whose `sources` include the ID → `needs-review`", but flipping an `archived` page (which §7 defines as excluded from index and lint) back to `needs-review` resurrects dead history into active scope, contradicting the archive's purpose. So the cascade flags only NON-archived citing pages (`active`/`pending-review`/`needs-review`) → `needs-review` + a `retraction` issue; `archived` citers are left untouched. Also: `wiki source retract` on an already-retracted source is a state conflict (exit 3, idempotent no-op reported via `StateConflictException`), NOT a blocking input error (exit 1) — consistent with re-advancing a ledger to its current state.
- **H. `IssueKind` is a closed enum broader than the §11 lint table.** The §11 table lists the 9 *advisory lint* kinds. But the system also files issues from non-lint workflows: review `reject` (§15) and source `retract` (§14, which literally references `wiki issues list --kind retraction`). So the closed `IssueKind` vocabulary is those 9 lint kinds PLUS `review-rejected` (a human rejected a pending page; the agent must revise) and `retraction` (a cited source was retracted; the page needs repair). These MUST be distinct kinds — reusing a lint kind like `pending-backlog` for a rejection collides on the Issues merge key `(kind, subject)` and silently corrupts the unrelated lint record's detail/occurrences (the reflect-loop signal). `review-rejected` is added in Task 23; `retraction` in Task 24.
- **K. The review shadow holds the last REVIEWED body, and reject restores the prior status.** §15 said `page upsert` under the gate "preserves the previous body" — implemented literally, that overwrote `.wiki/review/<id>.prev.md` on *every* gated update. Two updates before a review therefore left the shadow holding the first *un-approved* edit, and rejecting restored that: the page landed `active` carrying content no human ever approved, which is precisely the outcome the gate exists to prevent. So the shadow is written only when none already exists — the first gated update after a review captures the reviewed body, and subsequent updates leave it alone. `approve`/`reject` clear it, re-arming the capture. Second half: `reject` on an update hardcoded `status: active`, silently clearing the flag on a page that was `needs-review` before the edit. The pre-gate status is now captured alongside the shadow body and restored with it; `active` is only the fallback when no captured status exists (a shadow written by an older build).
- **L. `--allow-dangling` files its issues at write time.** §11.4 already said permitted forward references "are then filed automatically as `dangling-link` issues rather than silently ignored", but the upsert only *returned* the targets in its `danglingFiled` envelope field and left the actual filing to whenever `wiki lint` next ran. The field name asserted something untrue, and an agent that upserts with `--allow-dangling` and then reads `wiki issues list` saw nothing. Upsert now calls `Issues.Upsert(DanglingLink, <page-slug>, …)` itself, using the same `(kind, subject)` merge key lint uses — so a link that stays dangling accumulates occurrences on ONE record across both paths instead of forking into two.
- **M. An explicit vault path must be a vault.** §8's resolution order (`--vault` → `WIKI_VAULT` → walk up from CWD) only validated the walk-up branch, which stops at a `wiki.yaml` by construction. The two explicit branches accepted any string: `wiki page list --vault ./typo --json` returned `{"ok":true,"data":[]}` with exit 0, making "this vault is empty" and "this path is not a vault" indistinguishable to the agent that is supposed to trust `ok`. Both explicit branches now require `wiki.yaml` at the resolved root and raise `no-vault` (exit 1) otherwise. `wiki init` is exempt — it is the command that *creates* the `wiki.yaml`, so it takes its target path as an argument rather than through resolution.
- **N. The category-in-use rule is enforced, on config load.** §5's "removing a category that sources still reference is a blocking config error" had no implementation: `VaultConfig.Load` validated syntax, kebab-case and duplicates but never looked at `raw/`. Enforcement now lives in the config-load path used by commands (not in `VaultConfig.Load` itself, which parses a file and knows nothing about a vault), so a config that has lost a referenced category fails every command that reads it, per "blocking config error". Two carve-outs keep it usable: `wiki category …` is exempt, because `wiki category add <missing-id>` is the intended repair and a check that blocks its own fix is a trap; and the error names the offending category, the sources referencing it, and the exact `wiki category add` line to run. Cost is one frontmatter scan of `raw/*.md` per invocation of a config-reading command, which is the same scan `source list` already does.
- **O. `wiki search` covers `raw/` sources, and reports truncation.** §8 scoped search to "frontmatter + bodies" without saying whose; the implementation read wiki pages only, so the agent's one text-search primitive was blind to the raw material the wiki is built from — with no way to find which source mentioned a term except reading files directly, which §13's retrieval playbook forbids. Search now scans pages and sources both; each `Hit` carries `kind: "page" | "source"`, and `--kind` filters to one or the other (`--type` continues to filter page types and implies `--kind page`). Separately, `--limit` used to stop the scan silently, so a truncated result was indistinguishable from an exhaustive one; the result is now an object `{hits, truncated, scanned}` rather than a bare array.
- **P. Human-mode errors render as Spectre, not JSON.** §8 says "human-facing output uses Spectre.Console rendering", and success paths did — but every failure path emitted the raw JSON envelope regardless of `--json`, so an interactive user got `{"v":1,"ok":false,…}` with `'`-escaped quotes. Failures now render as a Spectre error line (code, message, and `path` when present) unless `--json` was passed. The envelope, the error codes, and the exit codes are unchanged in both modes — this is presentation only, and `--json` output is byte-for-byte what it was.

## Appendix C — Portability and content amendments (2026-08-16)

Resolved while working the issues filed on 2026-08-16. Same standing as Appendix B: these override the original text where they conflict.

- **Q. Source hashing is newline-insensitive, and legacy hashes are tolerated rather than migrated.** (issue #5) `source add` hashed the raw result of `File.ReadAllText` with no normalisation, so the same document produced a different `sha256` depending on whether it arrived with CRLF or LF — and `duplicate-source` therefore missed on a vault shared between machines through git, on a source fetched once on Windows and once on Linux, and on any inbox pipeline that rewrites line endings. Content-addressed dedup that is sensitive to invisible whitespace is not content-addressed. Line endings (CRLF *and* lone CR) now normalise to LF before hashing, and the normalised form is what gets written to `raw/` — `raw/` is immutable *content*, not a byte-for-byte forensic copy, and the vault is already committed to markdown-on-disk portability. **Migration:** existing vaults are not rewritten. Rewriting every source's frontmatter to fix what is effectively a cache field is a much bigger hammer than the problem, and `wiki reindex` explicitly rebuilds `.wiki/` from the markdown alone — `sha256` lives in `raw/` frontmatter, not in the cache, so reindex is the wrong lever. Instead the dedup scan is legacy-tolerant: for each existing source it compares the candidate hash against the stored `sha256` *and*, if that misses, against a hash of the stored body computed the new way. Sources registered by an older build therefore keep deduping correctly without their bytes changing. Cost is one hash per `raw/` file on `source add`, a rare and already-IO-bound command. The forward-slash path normalisation that was copy-pasted at six call sites moved onto `Vault.RelativePath` in the same pass — a separator convention is a property of the vault format.
- **R. `source add` rejects non-text content.** (issue #4) `SourceService.Add` read every registered file with `File.ReadAllText` and no check that the bytes were text, so handing it a PDF, a `.docx` or an image *succeeded*: the mojibake was hashed, wrapped in source frontmatter, written to `raw/`, and entered in the ledger as `registered`. Nothing downstream caught it — the agent read the garbage back through `wiki source show` and dutifully wrote a summary page from it, and `wiki lint` could not see the problem because it is semantic, not structural. Registration now rejects with `source-not-text` (exit 1, nothing lands) when the content contains a NUL byte in the first 8 KB or fails a strict UTF-8 decode. Deliberately a **content** check rather than an extension allowlist: an extension tells you nothing useful, and a `.md` file containing a pasted PDF blob should still be rejected. A UTF-8 BOM is stripped as an encoding artefact of the producer rather than treated as content. This is a precondition for bulk registration (amendment T), not a nicety alongside it.
- **S. The CLI fixes its own stream encoding, and the two body sources are mutually exclusive.** (issues #6, #7) Nothing set `Console.OutputEncoding`/`InputEncoding`, so on Windows the standard streams used the console code page: a body piped in on `--stdin` containing an accented name, a curly quote, CJK or an em dash could be decoded wrong and stored corrupted (the write succeeds; the corruption is silent and permanent), and the `--json` envelope could be emitted in a non-UTF-8 encoding, which is a contract violation for everything parsing it. The CLI is the only thing that writes to the vault, so it guarantees the encoding rather than inheriting it: the real process entrypoint wraps the raw standard streams in explicit UTF-8 (no BOM — a BOM in front of a JSON envelope breaks strict parsers) and best-effort sets the console's output code page for display. `Main(string[], TextWriter, TextReader)` — the in-proc test overload — is untouched, which is what keeps this testable. Separately, `--body-file` (already accepted by `page upsert` and `schema propose`) now shares one resolver with `--stdin`: the file is read as UTF-8 explicitly rather than inheriting a default, and supplying **both** flags is a `body-source-conflict` validation error rather than a silent preference for one of them.
- **T. `wiki source scan`: bulk registration, one category per inbox.** (issue #8) Registration was manual and one-at-a-time, which conflated **editorial judgement** ("does this belong in my knowledge base" — genuinely the human's) with **mechanical registration** (typing the command — pure friction, with no gate value, because sha256 dedup, the ledger, `source impact` and `source retract` already make a bad registration cheap to detect and cheap to undo). `wiki source scan <dir> --category <id>` moves the human *upstream*: they drop files into an inbox and curation becomes "what you put in the folder" rather than "what you type". It is **idempotent by construction** — content is hash-deduped, so re-scanning is a no-op, which is what makes it safe on cron/Task Scheduler/every agent tick and removes any need for a filesystem watcher (watchers are flaky across OSes and effectively untestable). **The category/title question is settled conservatively:** `--category` is required and titles are derived deterministically from filenames. Registering under a placeholder "unresolved" category would need a reserved id the human's closed taxonomy does not contain — breaking `HasCategory` and amendment N's category-in-use rule, and putting a CLI-owned magic value into a human-owned config — and it would not actually reuse the review gate, which gates *pages*, not source registrations. So the **inbox directory is the editorial decision**: one inbox per category. A provisional title costs nothing, because the agent rewrites it into the summary page's title on the very next ingest step. Other settled details: the scan is **recursive** (real inboxes acquire subfolders on their own; `--dry-run` plus dedup keeps that safe), dot-prefixed files and directories are skipped as tooling artefacts, empty/whitespace-only files are skipped rather than registered, `origin` records the file's path within the inbox instead of the `"manual"` default, an inbox **inside the vault** is rejected (`scan-dir-in-vault`) because it would launder the vault's own generated output back in as source material, and **failure isolation** is absolute: a rejected file is reported as its own entry carrying the error code `source add` would have exited with, and the command still exits 0 — the batch ran, and what happened to each file is data, not a failure of the scan. The `AGENTS.md` template and the shipped skill are amended in the same change: the agent may now perform registration from a directory the human has *named as an inbox*, and may still never decide what belongs in the vault.
- **U. `wiki category propose`: categories get the propose/approve channel every other human-gated thing already had.** (issue #9) Categories remain the human's — if the agent could mint them directly the taxonomy would drift into `article` / `articles` / `blog-post` / `blogpost` within a week, which is precisely the decay this project exists to prevent, and nothing here changes that. What is closed is an **asymmetry**: pages route through the review gate (§15) and `AGENTS.md` routes through the reflect loop (§13), but categories had neither — the agent hit `unknown-category` and the only available instruction was "report it", leaving the human to work out unaided what the new category should be and why. `wiki category propose <id> --description "…" [--rationale "…"] [--sources id1,id2]` records a proposal; `proposals`/`approve`/`reject` mirror `schema`'s verbs exactly; approving performs the `category add` the human would otherwise have typed, and is still the only route to a `wiki.yaml` write. **The `--sources` list is the point:** citing the source ids that fit no existing category is what makes the decision reviewable rather than a judgement call about a name in the abstract, the same role recurring issue ids play in a `schema propose` rationale, so those ids are validated against the idmap (`unknown-source`) rather than accepted as prose. **Has `category` earned its gate?** The issue asks that first, and the answer moved while these issues were being worked: before amendment T, `category` was consumed only by source frontmatter, `source list --category` and amendment N's in-use check — thin enough that open-set `tags` might have been the better primitive. `wiki source scan` makes a category the **routing key for an entire inbox directory**, an editorial decision the human makes once instead of per file. That is a real job, so the gate stays. **Separate store, not a shared one.** `.wiki/category-proposals.json` is its own file with its own type. The shapes are not close enough to share: a schema proposal is (section heading, new full section text) applied with `SectionLocator.Replace` against `AGENTS.md`; a category proposal is (kebab id, description, cited sources) applied with `CategoryService.Add` against `wiki.yaml`. Sharing would mean overloading `Section` as a category id and `NewText` as a description, and it would then leak — `wiki schema proposals` would list category proposals as `AGENTS.md` amendments, and `wiki schema approve` on one would fail trying to locate a section named after a category. Same pattern, separate state. Separately and needing no code: *suggesting an existing* category at registration time is `wiki category list --json` plus the source content, so the ingest playbook now says to do that first and to propose only when nothing fits.
- **V. `content-loss`: generation loss gets a detectable signature, on the write path only.** (issue #11, part C) Every §11 lint check is a pure function of the vault's *current* bytes, which is exactly why none of them can see a fact that was there last week and is not there now: the replaced body is gone by the time lint runs. Only `page upsert --id` holds both versions, so only the upsert can measure the loss. That matters because `--id` replaces the entire body, so every re-integration is a full rewrite by a model holding the old body plus one new source — a fact from the first source can evaporate on the pass that integrates the seventh, and in a retrieval-first vault that surfaces as a **false negative**: the right page is returned and the fact you needed is silently gone. "The vault never knew that" and "the vault forgot it on Tuesday" are indistinguishable at the point of use. **How removal is measured, settled:** structurally — which wikilink targets and which cited source ids the page carried before and no longer carries — not by line diff. A naive line diff scores every legitimate rewrite as near-total deletion, which makes the signal useless; counting references maps directly onto "this page used to connect to X and no longer does", is cheap, and is exactly the dumb structural proxy the existing checks already trade in (amendment F). It explicitly does **not** claim to catch a fact stated in prose with no link attached — nothing deterministic can — but it catches the version of that failure that leaves a footprint, which is most of the ones that matter in a graph the agent navigates by link. Old/new body line counts ride along in the envelope as unthresholded context. **The report is in the envelope on every update**, so the agent sees it in the same tick that caused it and can self-correct immediately; that feedback loop is most of the value, and an issue filed for a human to read days later is worth much less. A `content-loss` issue (its own `IssueKind`, per amendment H's collision rule) is filed only above `lint.content_loss_percent` — a new **optional** `wiki.yaml` key defaulting to 25, optional because a config that was valid yesterday must not brick the CLI today. Legitimate large deletions exist (splitting an `oversize` page), so the finding never blocks the write and is resolvable with a note like any other issue kind.
- **W. `wiki eval`: a deterministic retrieval-quality signal, and a new exit code for it.** (issue #11, part A) Every lint check is deliberately non-semantic and says so in its own comments, which means **a vault of well-linked, correctly-sized lorem ipsum passes the full suite**. That is the right design — determinism is why the CLI/LLM split works — but it left no quality signal at all, and volume stops being capped by human attention the moment an inbox is scanned on a schedule (amendment T): failures tolerable across 20 hand-curated sources are invisible across 500 auto-ingested ones, and the failure mode is silent and monotone. `wiki eval` scores the vault's routing against golden questions in a human-owned `eval.yaml` at the vault root. **The metric falls out of the existing design:** the retrieval playbook budgets "at most 10 candidate pages", so the measure is **recall@k with k defaulting to 10**. Expectations are "must include", never exact sets, so they survive vault growth instead of breaking every time a page is added. **Routing is simulated deliberately dumbly** (amendment F): `score = 3 × (distinct question terms in title+summary) + 1 × (distinct terms in body)`, zero-scoring pages are not candidates, ties break on slug ordinal, archived pages are excluded as `index.md` excludes them. The 3:1 weighting is the point rather than a tuning knob — `summary` is the most important text in the vault because it is what `index.md` routes on and the playbook forbids scanning bodies to find relevance, so a vague summary does not degrade a page, it makes the page **invisible**. That is a retrieval bug, not a prose-style issue, and weighting the routing surface above the body is what makes it show up in the score. **Ownership:** the file is human-owned and the CLI never writes it — the "CLI is the only writer to the vault" invariant leaves the agent no route to author it anyway, and letting the model write its own exam defeats the point. Agent-proposed questions, if ever wanted, route through a propose/approve channel like amendment U's. **Exit code, decided explicitly:** a failing eval is not "your input was rejected", so reusing exit 1 would muddy the one contract the agent branches on. Reporting is always exit 0; the opt-in `--fail-under <score>` exits **4**, a code no other command produces, meaning only "the measurement came in under the bar you set" — and the full report is still emitted, because a caller that set a bar needs to know *which* questions missed. **None of this goes into `wiki lint`.** Lint's value is that it is deterministic, free, and that "clean" means something precise; mixing in a measurement that depends on a human-authored question file would spend that asset. `eval` is its own command, and content-loss is filed like any other issue kind.
- **X. `wiki audit`: the agent judges, the CLI records.** (issue #12) Amendments V and W cover *retrieval* (does the router surface the right pages) and *removal* (what a rewrite dropped, structurally). Neither can say whether a page's claims are actually supported by its cited sources, and that is the failure that matters most in a retrieval-first vault: a confidently wrong page gets cited later without rechecking, which is the entire reason for building the wiki. It also covers **citation rot** (`--sources` is a list of ULIDs and nothing verified the claims derive from them) and **empty calories** (a page that restates its wikilinks without carrying a thesis — well-linked, right-sized, fresh, and saying nothing). All three need semantic judgement. **The CLI having no LLM access is the shape of the feature, not a blocker**, and it is the same split every other part of the system already uses: the CLI does selection and bookkeeping (`wiki audit next` → `wiki audit record`), the agent is the model, the human disposes. No model in the binary, no network call, nothing nondeterministic behind the wall. Findings land as issues, so a recurring semantic finding is exactly the evidence the reflect loop was built to act on. **Retrieval-first makes it cheap:** faithfulness only needs to hold for pages that actually get retrieved, so this is never a whole-vault sweep — which makes **selection** the interesting design problem, not judgement. The best signal would be real retrieval frequency, which needs a retrieval log that does not exist; that log is deliberately **not** built here — it would also let amendment W's golden questions be harvested from real usage instead of hand-authored, so it has to earn its keep on its own merits rather than as a dependency of this. Selection therefore uses heuristics the vault already has, in priority order: pages carrying an open `content-loss` issue (spending the expensive check where the free structural one already pointed — the reason C shipped before this), then never-audited/least-recently-audited, then most cited sources, then slug ordinal so two runs on an unchanged vault pick the same page. Pages citing **no** sources are not candidates at all: there is nothing to check claims against. **`--note` is required for an `unsupported` verdict** — "this page asserts X, no cited source says X" is the entire content of the report, and a finding nobody can act on is worse than none. **False positives are expected.** A verdict is a finding for a human to weigh, not a fact: it gates nothing, and `unsupported-claim` is resolvable with a note like every other kind. The adversarial framing — receive the page and its sources cold, with none of the authoring context, and be prompted to refute rather than confirm — lives in the agent instructions, because it is an instruction to the model and the CLI cannot enforce it. Sampling, not sweeping: one page per tick, consistent with the one-unit-of-work-per-tick rule. `.wiki/audits.json` holds the last verdict per page id (not slug — a rename keeps the id, and an audit is a statement about the page, not its filename); it is historical state in amendment A's sense, so `reindex` leaves it alone.
- **Y. `wiki links check`: external URL liveness as an opt-in command, never as a lint check.** (issue #2) `[[wikilinks]]` are already checked deterministically at write time; external URLs got none of that — a page could cite a URL that 404s and nothing noticed, so provenance for external material was asserted and never verified. **Why it must not go into `wiki lint`:** every existing check is a pure function of the vault's bytes (same vault in, same findings out, offline, instantly). An HTTP probe breaks all four — network, slow, and non-deterministic (429s, redirects, captive portals, sites that 403 anything without a browser UA). The real damage would be to the reflect loop: issues merge on `(kind, subject)` and `occurrences` is the signal that a deficiency is *recurring* (§12), so a finding a flaky network can produce turns `occurrences` from "this problem persists" into "the wifi flaked again", corrupting the one measurement the amendment workflow reads. It also cannot gate the ledger — the `linted` precondition compares `.wiki/lint.json` against a source's `integrated` timestamp, and making ingest completion depend on reachability would strand sources for reasons unrelated to the vault. So: separate command, opt-in, never a precondition, never touching `lint.json` or the ledger, never blocking a write. **Settled open questions.** *(1) New `IssueKind`.* `broken-external-link`, distinct from `dangling-link` — reusing that kind would collide on the `(kind, subject)` merge key and corrupt the wikilink record's detail/occurrences, exactly the failure amendment H documents. There is a test for a page carrying both at once. *(2) Result caching: not implemented, deliberately.* A TTL cache in `.wiki/` is derived state `reindex` would need a story for, and its correctness would hinge on wall-clock — precisely the nondeterminism this command exists to keep out of everything else. The rudeness it would mitigate is handled the cheap way instead: probing is per **distinct URL**, so a link repeated across the vault costs one request, and `--concurrency` (default 4) bounds the burst. *(3) What counts as broken.* Only 404, 410, and DNS/connection failure. 403, 429, timeouts and 5xx are `unverified` — reported but **never filed**, because a soft state is more honest than a false positive and only definitive failures earn a place in the queue an agent works. *(4) Does this reach the AOT binary?* Yes, and the network is still opt-in *within* the command: without `--external` it is a pure offline inventory that opens no socket, which also means the whole feature is usable and testable with no network at all. `System.Net.Http` is AOT-supported and TLS comes from the platform (SChannel/OpenSSL) rather than being statically linked, so no certificate stack is pulled in. **The binary-size delta was measured on CI's four-RID publish and is real: roughly +1.5–1.8 MB compressed, about +50%, on every target** (win-x64 3.36→4.90 MB, linux-x64 3.60→5.43 MB, linux-arm64 3.44→5.21 MB, osx-arm64 3.54→5.27 MB; same packaging both runs, and the links-check change was the only code between them). That is substantially more than the "modest" cost this was expected to carry, and it is paid by every user for one opt-in diagnostic. **Accepted anyway, deliberately:** ~5 MB is still small in absolute terms for a single-file native binary with no runtime to install, which is the property §16 actually cares about, and the alternative — conditional compilation behind an MSBuild switch — would mean the shipped default binary and a locally-built one disagree about which commands exist, which is a worse contract for an agent to reason about than a larger download. Revisit if a second network-shaped feature ever wants in, or if the absolute size starts mattering for distribution. *(5) Spec placement.* §2's "no PDF/image/URL ingestion" non-goal is narrowed above rather than contradicted: it rules out *ingestion*, and nothing here fetches, archives, or stores anything behind a URL. This is liveness only.

---

## Appendix D — Recovery amendments (2026-09-05)

Same standing as Appendices B and C: these override the original text where they conflict. (Single letters end at Z; a further amendment continues `AA`.)

- **Z. A null `integratedAt` is an unwitnessed integration, and any recorded lint run clears the `linted` precondition.** (issue #23) Two individually-correct behaviours collided into a permanently unadvanceable ledger entry. `Ledger.Reconcile` promotes a reindex-derived entry to `integrated` on the entity/concept citations in the markdown — which genuinely do prove integration — but leaves `IntegratedAt` null rather than stamp a transition timestamp it never observed, because fabricating one is exactly what amendment A forbids. `CheckLintPrecondition` then read that null as "no lint ran at or after integration" and rejected. **Those are not the same statement.** The precondition exists to assert an ORDERING (this lint ran after this integration); a null means the other side of the comparison does not exist, so no lint run — past, present, or future — could ever satisfy it. The entry was stuck at `integrated` forever, `advance` was precondition-gated, `source retract` touches source status rather than ledger state, and `reindex` merge-preserves the null rather than reseeding it, so **nothing in the CLI could repair it**. That is sharpest because `reindex` is documented as *the* recovery tool: the repair path created a state no command could repair, and the error told the operator to "run `wiki lint`", naming a remedy that cannot work however many times it is tried. **The fix is to drop the ordering claim, and only where there is nothing to order against.** A null `IntegratedAt` on an entry at `integrated` or beyond is an *unwitnessed* integration; a recorded lint run of any age satisfies the precondition. The substance survives, because "a lint actually ran" is still checked unconditionally — `linted` remains unreachable in a vault that has never been linted, which after a `.wiki/` wipe is the state the vault is in until `wiki lint` runs, so the canonical recovery is still reindex-then-lint-then-advance. Accepting the null is also the reading *consistent* with amendment A's honesty argument rather than against it: refusing to claim an ordering you cannot know is the same instinct as refusing to invent the timestamp in the first place. **Rejected alternatives.** A distinct error code (`integration-unwitnessed`) would let an agent branch instead of looping, but branch to *what* — the entry stays unadvanceable, the work queue stays non-empty, and `ingest status` keeps reporting outstanding work that can never be completed. A `wiki ingest repair` command or `advance --force` would hand the agent a general escape hatch around every precondition to solve one specific accounting gap, which trades a wedged row for a blunt instrument that undermines the gating design everywhere else. **Two adjacent cases are deliberately NOT folded in.** A non-null timestamp that will not parse is corrupt state rather than absent history, and stays rejected — with its own message, because advising a lint re-run there is the same misdirection in a different costume. And a source not integrated *yet* also has a null `IntegratedAt`, but its transition is still ahead of it and will stamp one, so `entry.State >= Integrated` is what distinguishes the two; `ingest resume`'s `expectedArtifacts` respects that split, since the resume plan is the instruction sheet an agent reads after losing context and naming an unsatisfiable goal there is how the loop started. **Why the cost is worth stating:** anything treating `ingest status` as a work queue never goes idle with a wedged row in it. The reporting deployment had an hourly sweep waking an LLM agent whenever the queue was non-empty, so one unadvanceable entry bought an agent session every hour, indefinitely, at real cost — a bug whose blast radius is measured in dollars per day rather than in incorrect output.

## Appendix E — Standalone metadata amendment (2026-10-20)

- **AA. `--version` requires nothing else.** (issue #27) The blanket flag and
  envelope requirements in agent instructions conflicted with the already
  supported standalone version check. `wiki --version` (Windows:
  `wiki.exe --version`) is executable metadata, not a vault operation. Invoke
  the explicit executable with `--version` only; require exit 0 and a non-empty
  plain-text version, not a JSON envelope. No `--vault`, `--json`, `WIKI_VAULT`,
  configuration, readable/initialized vault, schema amendment, or policy
  approval is required. The path must not read, initialize, validate, or mutate
  a vault or inbox queue. Combining `--version` with other flags remains
  unsupported. Explicit vault/JSON requirements remain for agent vault
  operations. Update installed skill copies, automation prompts, and existing
  vault instructions to carry the exemption; binary updates and `wiki init`
  do not refresh them. A vault owner can merge it into existing `AGENTS.md`
  without overwriting customizations, but this is never a prerequisite for
  inspecting the executable. Functional coverage runs the real CLI process
  outside a vault with `WIKI_VAULT` absent or invalid, and with invalid vault
  configuration/state; output, exit status, directory layout, and existing
  vault/queue bytes are checked without requiring an envelope.

## Appendix F — Persona amendments (2026-11-13)

- **AB. Persona-source categories and the `persona: candidate` flag.** (issue
  #49, ADR 0001) §5 said a category is an id and a description; §7 said the
  page frontmatter set is closed. The persona (issue #41) needs the owner to
  say which material he endorses, without the vault guessing authorship and
  without knowledge pages linking to the persona. So a category may carry
  `persona-source: true`: the owner endorses what lands in it, per category,
  all or nothing (a mixed inbox gets split). The value must be `true` or
  `false`, and any other key on a category is a config error, because a
  mistyped endorsement that is silently ignored is worse than a failed load.
  `wiki page upsert` sets `persona: candidate` on a page when at least one (every one since amendment AV)
  source it cites belongs to a persona-source category, and omits the key
  otherwise. The flag is re-derived on every full-body write (new content
  re-raises a flag a distillation pass cleared; a page that stops citing
  endorsed sources stops being a candidate) and is carried unchanged by
  status changes, renames and review rejects. `candidate` is the only legal
  value; lint and every page read accept it, and reject anything else as
  `frontmatter-schema`. This is the only change persona makes to the page
  schema.

- **AC. `PERSONA.md`: a fixed four-section schema, read by `wiki persona read`, checked by lint.** (issue #48; decisions in issues #31, #33 and ADR 0001) The owner's persona is one small file at the vault root, outside `wiki/`, so it is never a knowledge page, never indexed and never searched. **Format.** A frontmatter block with exactly three scalar keys — `schema_version: 1`, `last_distilled: <yyyy-MM-dd>`, `audit_entry: <audit-log entry that produced the file>` — then an optional `# ` title and four `## ` sections in this order: `Values` (max 10 lines), `Principles` (max 15), `Tone of voice` (no line cap), `Boundaries` (max 10). Every non-blank line inside a section is one entry; a leading `- ` or `* ` is presentation and is stripped. An entry is at most 200 characters, counted in Unicode scalar values so non-ASCII text is not penalised. The file holds no links and no ids: it must read as a standalone document, and knowledge pages never link to it (ADR 0001). **Ownership.** Only the `wiki persona` command group writes it; ingest has no path to it. This amendment adds the read side only — writing arrives with persona changesets. **Read.** `wiki persona read` is lenient: it returns whatever entries it can find, with frontmatter fields null when absent or malformed, because an assistant is better served by the lines that are there than by nothing; reporting a malformed file is lint's job. A vault without the file reads as an empty persona with `exists: false`. **Lint.** One issue kind per rule, all with subject `PERSONA.md`, because issues merge on `(kind, subject)` and a shared kind would let the rules overwrite each other's detail and occurrences; a rule broken several times files one issue listing every occurrence. The structural rules are **errors** and tone of voice past 600 words is a **warning**; the lint report's per-kind `counts` now carry that `severity`, and every pre-existing kind reports `warning`. Lint still exits 0 on errors — it reports and files; it does not gate. The errors are exactly the rules a persona changeset will have to pass before it can be queued, so the rules are defined once and shared. **Not in this amendment:** the evidence rules (two supporting pages for a line distilled from endorsed notes, and the stale-evidence warning) need the audit log and arrive with it; and ids are not detected beyond links, because no id format is reliably distinguishable from prose (amendment AZ now flags the shapes that are).

## Appendix G — Vault lock amendment (2026-11-13)

- **AD. One vault-wide lock; a busy vault is exit 5, `vault-busy`.** (issue
  #46, design in #36) The MCP server runs CLI steps in-process and a manual
  `wiki` run is a separate process writing the same vault, and nothing kept
  them from interleaving a read-modify-write. Every command now runs inside
  one vault-wide lock, taken as the outermost step of the read and mutation
  boundaries: shared for read commands, exclusive for mutating ones, held for
  exactly one CLI step (so later boundary steps — the audit append and
  rotation — run inside it). It is an OS file handle on `.wiki/lock`
  (`wiki init` creates the file), so a crashed or killed process releases it;
  there is no flag or PID file to get stuck. On Unix .NET implements the
  share modes with `flock(2)`, which is per open file, so two commands in one
  process exclude each other as well; `DOTNET_SYSTEM_IO_DISABLEFILELOCKING`
  disables it. `init` takes no lock: its target is not a vault yet. A
  command waits up to the lock timeout (`--lock-timeout <seconds>`, else
  `WIKI_LOCK_TIMEOUT`, else 10 s; `invalid-lock-timeout`, exit 1, for a value
  that is not a non-negative number). On timeout it fails with `vault-busy`
  and **exit 5**, before reading or writing anything. Not exit 3: exit 3
  means "already done, move on" and is reported over MCP as a success, while
  a busy vault means "not done, retry" and must surface as an error. The
  timeout never cancels a step that already holds the lock. Guarantee: local
  storage only; network filesystems are outside it.

## Appendix H — Audit log amendment (2026-11-13)

- **AE. Every mutation appends one line to a hash-chained audit log.** (issue #44; design in #35, transport field in #34) `.wiki/ledger.json` is a rebuildable snapshot and `wiki/log.md` has no integrity and skips five mutations (`schema propose`, `category add`, `reindex`, `init`, lint's drift rewrites), so neither can say verifiably what changed. Every command classified `Mutate` (issue #42) now appends exactly one line, through one step on the mutation boundary rather than per command; reads append none. A line is `<utc> | <action> | <subject> | key=value… | exit=<n> | via=<cli|stdio|http|http+token> | prev=<sha256> | hash=<sha256>`, where `hash` is the SHA-256 of everything before ` | hash=` and `prev` is the previous line's hash (64 zeros on the first). `|`, `%`, line breaks and a leading `@` in values are percent-escaped. A value of the form `@<sha256>` references `details/<sha256>.txt`; values over 200 characters move there automatically, so the chain covers details without bloating lines. **Fail closed:** the log is opened and its last line checked before the command runs; if that fails the command does not run (exit 2, or `audit-chain-broken` for an unsealed or altered last line: exit 3 as first written, exit 6 since amendment AJ) and the vault is byte-identical. A command that throws `ValidationException`/`StateConflictException` wrote nothing and gets no line; any other exception gets a line with `error=` instead of `exit=`, because it may have written part of a change (since amendment BC that change is rolled back first and the line says so). **Location:** `audit.path` in `wiki.yaml`, default `audit/audit.log`, rejected inside `.wiki/`, which `reindex` regenerates. **Origin:** `via` records the transport and whether a token was used, never a client identity (#34). It is passed into `App.Main` as a typed value by the MCP adapter, never through argv or the environment, so a remote caller cannot claim to be the CLI. **`wiki audit`** (bare) reports the live segment's chain (each line sealed, chained, and its detail files matching) separately from the faithfulness counts; a broken chain is reported with exit 0 and `chain.intact: false`. Blocking writes after a break, re-anchoring, rotation and `--deep` are amendment AJ (issue #45). `wiki/log.md` and the ledger are unchanged.

## Appendix I — MCP amendments (2026-11-13)

- **AF. `wiki mcp` over stdio.** (issue #54, spec issue #41) §2 kept the CLI
  the only interface. `wiki mcp` now serves the vault to MCP clients over
  stdio from the same binary. The vault is resolved once at startup
  (`--vault`, `WIKI_VAULT` or the working directory) to an absolute path,
  and the server refuses to start (`no-vault`, exit 1) when it cannot be.
  Every tool is a thin sequence of CLI steps run in-process with argv built
  only from typed arguments (option values as `--opt=value`, an empty
  value as `--opt ""` (issue #62), positional values after `--`) plus the bound `--vault` and `--json`, so validation,
  the vault lock, the audit log and logging apply per step exactly as on the
  command line. Tool results: all steps exit 0 → `isError: false`,
  structured content `{v, ok, data:{<step key>: <data>}, errors, exitCode:0,
  completedSteps}`; a step exits non-zero → the sequence stops and the
  structured content is that step's envelope unchanged plus `exitCode` and
  `completedSteps`, with `isError: true` for every exit except 3 (state
  conflict, idempotent no-op; exit 5 `vault-busy` is an error). Unknown tools and arguments that fail the
  tool's input schema (missing, wrongly typed or undeclared) are JSON-RPC
  `InvalidParams` errors. First tools: `search_wiki` (`search`, or `index
  show` without a query) and `read_page` (`page show`, `page backlinks` with
  `backlinks: true`). The `dotnet tool` channel now needs the ASP.NET Core
  runtime.
- **AG. Per-instance tool narrowing.** (issue #60, decision #30 "Exposure")
  Every tool is exposed by default, approvals and repair included. One
  server instance removes tools with `--exclude-tools <name,...>`
  (repeatable, comma-separated, blanks ignored), else the
  `WIKI_MCP_EXCLUDE_TOOLS` env var in the same format; the flag, when given,
  replaces the env var rather than adding to it. Never `wiki.yaml`: the vault
  does not decide what its clients may do. Names are the advertised MCP tool
  names, matched exactly, so a tool added later is narrowable with no work of
  its own. The set is fixed at startup: removed tools are absent from
  `tools/list` and a call to one is the ordinary unknown-tool `InvalidParams`
  error; no tool argument (undeclared arguments are rejected) or request
  header can change it. A name that matches no tool refuses to start
  (`unknown-tool`, exit 1, the message lists the valid names), because a
  typo would otherwise silently leave the tool the operator meant to remove
  exposed.

## Appendix J — Persona changeset amendment (2026-11-13)

- **AH. Persona changesets: `persona distill`, `persona propose`, reviewed in `wiki review`.** (issue #50; design in #32 as narrowed by #33, ADR 0001) **Distill** is read-only: candidate pages (endorsed notes still flagged `persona: candidate`), the persona as `persona read` returns it, and the pending changeset or `null`. Scheduling is external. **Propose** takes one JSON changeset on stdin or `--body-file`: `{"reason": "…", "considered": [<page id or slug>…], "changes": [{"op": "add"|"change"|"remove", "section": "values"|"principles"|"tone-of-voice"|"boundaries", "from": "<current line, for change/remove>", "text": "<new line, for add/change>", "evidence": [{"kind": "page", "page": "<id or slug>"}]}]}`. `reason` is required. The CLI resolves each evidence reference itself to `{kind, page, path, hash}`, where `hash` is the SHA-256 of the page **body** (frontmatter is CLI-managed metadata, so clearing a flag or renaming does not make evidence stale). It then rejects (exit 1, nothing written) a changeset whose operations do not apply (`unknown-persona-line`, `duplicate-persona-line`), whose evidence page cites no persona-source category (`evidence-not-endorsed`), whose added or changed line lacks support (`persona-evidence`: at least two distinct endorsed pages, or any owner-stated evidence; tone of voice only from owner-stated text), or whose resulting `PERSONA.md` has any error under the amendment AC rules (`persona-lint`). Accepted, it is stored in `.wiki/persona-changesets.json` (the `proposals.json` pattern), rendered read-only to `persona/changeset.md` for Obsidian, and supersedes any open changeset; the propose audit line carries `supersedes=<id>`. The candidate flag is cleared on every `considered` page and every evidence page. A changeset with no `changes` but some `considered` pages queues nothing and only clears flags, so a pass that finds nothing persona-worthy still converges. **Review** goes through `wiki review`: `list` adds a row with `kind: "persona"`, a diff of `PERSONA.md` and the changeset; `approve <id>` re-applies the changeset to the current file (`changeset-stale` if it moved on), re-runs lint, and writes `PERSONA.md` canonically with `schema_version: 1`, `last_distilled` = the date the changeset was proposed, and `audit_entry` = the changeset id (the hash of the accept audit line since amendment AY); `reject <id> --note "…"` requires the reason (`reason-required`). Superseded or decided changesets are exit 3. **Audit.** `persona.accept | PERSONA.md | changeset=<id> | lines=+a ~c -r | evidence=<path>@<sha256>,… | decidedVia=cli|mcp | reason=… | changeset-detail=@… | ledger=@…`; `ledger` is every line of the new file with its evidence (carried forward for lines the changeset did not touch), and is what lint reads: a line the ledger does not support is the `persona-evidence` error. A `PERSONA.md` whose `audit_entry` names no recorded accept is not evidence-checked. `persona.reject | <id> | decidedVia=… | reason=…`. **Not in this amendment:** auto-accept (#51, amendment AM), stale evidence (#52, amendment AN), owner-stated evidence from the onboarding interview (#53, amendment AQ: evidence `{kind: "owner-stated", path: <transcript>, anchor: <answer>, hash: <answer sha256>}`).

## Appendix K — Write recovery amendment (2026-11-13)

- **AI. Interrupted writes are journaled and recovered by the next command; `repair-needed` when that would mean guessing.** (issue #47, design in #36 "Recoverable mutations" and "After an interruption") Atomic renames make each file crash-safe but not a command: `page upsert` changes a page, the idmap, the ledger, `index.md` and `log.md`, and a crash between them left a half change that nothing detected, plus (amendment AE) a window where the change was made but its audit line was not. **Journal.** Every change a command makes to a vault file goes through `AtomicFile.Write`/`AtomicFile.Delete` or `LogFile.Append`, and each first records the file's before-image (its bytes, its length for an append, or "absent") in `.wiki/journal`, flushed to disk before the file is touched. The journal is created at the first change, so a command that writes nothing leaves no trace. When the command returns, every touched file is flushed, its after-hash recorded, and the command's audit line sealed into the journal; only then is the line appended, and only once it is durable is the journal removed and success reported. A command that fails part way with an ordinary error is rolled back at once. **Recovery** runs in the next mutating command, under the exclusive lock, before it does anything else (a mutation-boundary step between the lock and the audit step). A journal whose command had finished (sealed) is *completed*: the touched files must still match their after-hashes, and the owed audit line is appended with its original timestamp unless the log already ends with it. A journal whose command had not finished has no end state to complete, so it is *rolled back* to the before-images (kept by decision, and reconciled with §3 in amendment AU) and the rollback is audited as its own line, `recover | <interrupted action> | outcome=rolled-back | started=… | files=<n>` — the interrupted change is never discarded silently. Anything recovery cannot decide — a touched file changed since, an audit log that gained other lines meanwhile (one shared by two vaults), a damaged journal — fails every write with **`repair-needed`, exit 2** (not 3, which reads as success over MCP; not 5, retrying will not help), naming the journal; the vault and log are put right by hand and the journal deleted. **Reads** never see a half change: a reader that finds an unfinished journal takes the lock exclusively for a moment and restores the before-images first (the next writer audits that rollback), and a completed-but-unaudited or ambiguous journal leaves the files consistent, so reads go on. **Guarantee:** local storage, a separate audit log per vault, and no outside editor touching the vault while a journal is pending (#36). The journal is the one file in `.wiki/` that is not rebuildable: deleting it gives up recovering that write. Directory entries are not flushed separately (.NET cannot), so a power loss can still lose a rename the OS had not persisted; process crashes and kills are covered.

## Appendix L — Audit chain amendment (2026-11-13)

- **AJ. A broken chain blocks writes until an explicit re-anchor; the log rotates into segments that stay in the chain.** (issue #45; design in #35) AE checked only the last line before a write, so an edit in the middle of the log was visible to `wiki audit` but did not stop the next mutation from extending a chain known to be broken. **Writes:** every mutation now verifies the whole live segment (each line sealed and chained, its detail files matching, its first line chaining from the manifest) under the vault lock before the command runs; any problem refuses it with `audit-chain-broken`, the vault byte-identical. **Exit code 6**, its own: AE first raised it as exit 3, but exit 3 means "already done, a no-op" and the MCP adapter (AF) reports exit 3 as a success, while here nothing was done and nothing will be until a re-anchor, so a client must see an error. It is not retryable like `vault-busy` (exit 5). `audit-chain-intact` stays exit 3: re-anchoring an intact chain genuinely is a no-op. Reads never verify the chain and keep working. **Re-anchor:** `wiki audit reanchor --reason "<why>"` (Mutate) is the one mutation allowed on a broken chain. It needs a non-blank reason (`missing-reason`, exit 1) and a broken live segment (`audit-chain-intact`, exit 3); then the live log is set aside byte-for-byte as an archived segment and the re-anchor line, carrying `reason=` and the number of `problems=`, starts the new live log. That line's `prev` is the SHA-256 of the archived bytes, which freezes the break exactly as found: the acknowledged problems stay visible to `--deep`, any later edit to that segment does not pass. **Rotation:** before a mutation, under the lock, a live log of at least `audit.rotate_bytes` (default 10 485 760) is gzip-compressed to `<stem>.<nnnnnn><ext>.gz` beside it (`audit.000001.log.gz`, …) and emptied; the command's line then starts the new live log, chaining from the archived segment's last hash. **Manifest:** `<stem>.manifest.json` lists the archived segments in order with `file`, `entries`, `lastHash` (the hash the next segment chains from: the last line's hash, or for a re-anchored segment the SHA-256 of its content), `sha256` of the uncompressed bytes, `reanchored` and `archivedAt`. The order of a rotation (segment file, then manifest, then empty the live log) is crash-safe: a live log still holding exactly the newest segment's bytes is recognised as already archived and emptied by the next mutation. Nothing is ever deleted, segments included; an unreadable manifest is set aside as `.unreadable` by a re-anchor, never overwritten. **`wiki audit`** still reads only the live segment, so it stays cheap; **`wiki audit --deep`** adds `deep: {intact, segments[]}`, one report per archived segment in order and the live one last, each checked on its own lines and against the hash the segment before it ends on (problem codes beyond AE's: `segment-missing`, `segment-unreadable`, `segment-mismatch`, `link-mismatch`, `manifest-unreadable`; line 0 means the segment as a whole). Writes refuse only on a live-segment break: a tampered archived segment is reported by `--deep` but does not block writes, because checking every segment on every write would grow without bound.

## Appendix M — MCP browse and maintenance tools amendment (2026-11-13)

- **AK. Browse and maintenance tools.** (issue #55) Four more intent tools.
  A tool covering several commands takes a selector argument, advertised as
  a JSON Schema `enum`; a value outside it, or a missing argument the chosen
  value needs, is an `InvalidParams` error like any other schema failure.
  Arguments the chosen value does not use are ignored.
  `browse_wiki` (`view`: `pages` → `page list`; `sources` → `source list`;
  `source` → `source show` then `source impact`; `categories` → `category
  list`). `check_health` runs `lint` (`fixLinks` → `--fix-links`), then
  `links check` (on by default, `links: false` skips it), then `eval` only
  with `eval: true`, because `eval.yaml` is optional and a missing one would
  stop the sequence. `--fail-under` is not an argument, so exit 4 cannot
  happen over MCP; the agent reads `data.eval.score`. `work_issues`
  (`action`: `list` | `show` | `resolve`) and `audit_page` (`action`:
  `next` | `record` | `list`) map one to one onto `issues` and `audit`.

## Appendix N — MCP write and admin tools amendment (2026-11-13)

- **AL. MCP write and admin tools.** (issue #56) Assistants can change the
  vault over MCP: `write_page` (`page upsert`; the body is a string argument
  handed to the command on stdin with `--stdin`, never argv),
  `rename_page` (`page rename`), `add_category` (`category add`),
  `retract_source` (`source retract`, its own tool so it can be excluded on
  its own) and `repair_vault` (`reindex`, then `page set-status` once per
  listed page; `pages` and `status` come together or it is an
  `InvalidParams` error). Results carry each step's data under its key; a
  key run once per item (`statuses`) is always an array. **Multi-step
  intents** stop at the first step that exits non-zero and return that
  step's envelope plus `completedSteps`; nothing is rolled back, because
  each CLI step is atomic on its own. **Cancellation**
  (`notifications/cancelled`) never interrupts a step: it is checked between
  steps, and the intent then returns the failure shape (`errors[0].code:
  cancelled`, `completedSteps`, no `exitCode`). Every step's audit line
  records the server's transport (`via=stdio`). `init` is not exposed.

## Appendix O — Persona auto-accept amendment (2026-11-13)

- **AM. `WIKI_PERSONA_AUTO_ACCEPT` accepts persona changesets without human review.** (issue #51, decided in #32) Off by default. `1`, `true`, `yes` or `on` (case-insensitive) turn it on; unset, empty, `0`, `false`, `no` or `off` leave it off; any other value fails `persona propose` with `invalid-persona-auto-accept`, exit 1, before anything is read or written, so a typo never decides the review mode. The variable is read per command from the process environment, so a manual `wiki` run and the MCP server (which runs the same CLI step in-process) behave the same. When on, `persona propose` validates exactly as amendment AH says (every rejection, `persona-lint` and `persona-evidence` included, still fails closed with nothing written) and then accepts the queued changeset exactly as `review approve` would: it covers every section, Boundaries included, and leaves nothing pending in `wiki review` or `persona/changeset.md`. The result carries `autoAccepted: true` and the changeset with `status: "approved"`. The step writes **one** audit line, the accept, not a propose line: `persona.accept | PERSONA.md | changeset=<id> | lines=… | evidence=… | decidedVia=auto-accept | reason=… | changeset-detail=@… | ledger=@…`, followed by `supersedes=<id>` and `cleared=<ids>` when the propose half did either. Lint reads the ledger off that line as it does for a reviewed accept. A pass that proposes no line changes queues nothing and writes the ordinary `persona.propose` line. **Risk, named once:** with it on, an agent's distillation pass rewrites the persona, Boundaries included, with no human in the loop; the evidence rules, lint and the audit trail are the only checks.

## Appendix P — Stale persona evidence amendment (2026-11-13)

- **AN. Stale persona evidence and the re-check proposal.** (issue #52; decisions #33 "Removed persona lines", "A category losing persona-source" and #35 "Staleness", ADR 0001) **Stale.** `wiki lint` judges every line of `PERSONA.md` against the evidence ledger of the accept its `audit_entry` names, looking the accept up in the live audit log and, when rotated away, in the archived segments. A piece of page evidence is stale when the page (found by id, so a rename is not staleness) is gone, its body no longer hashes to the recorded SHA-256 (frontmatter changes never count), or it no longer cites a source in a persona-source category. Owner-stated evidence is judged per answer (amendment AQ). **Warning, per line.** Each stale line is one `persona-stale-evidence` warning, subject `PERSONA.md#<section>: <line text>`, whose detail names each stale piece and why; lines resting only on intact evidence get none. **Re-check proposal.** The open issue *is* the re-check proposal: no changeset is generated, because which lines to keep, reword or drop is the distillation pass's judgement and the owner reviews it like any other changeset. `wiki persona distill` lists the open proposals that are still stale under `recheck: [{issue, section, text, evidence: [{page, path, slug, reason: changed|gone|not-endorsed, recordedHash, currentHash}]}]`. The pass settles each by proposing a `change` whose `text` equals `from` (re-confirm with current evidence; no longer a `duplicate-persona-line`), a reworded `change`, or a `remove`. **Retirement.** Lint resolves an open `persona-stale-evidence` issue once its line is no longer stale (re-confirmed, reworded, removed or the page restored), so retired evidence leaves no dangling warning; other kinds keep their manual lifecycle. The accept line, reviewed or auto-accepted (amendment AM) alike, gains `retired=<path>@<sha256>,…` listing every evidence reference the previous ledger held and the new one does not (removed and reworded lines, the old hashes of re-confirmed ones); the field is omitted when nothing is retired.

## Appendix Q — MCP review tools amendment (2026-11-13)

- **AO. Propose and decide over MCP; every decision records who decided.**
  (issue #58, decision #30 "Catalogue" and "Exposure") `propose_change`
  (`kind`: `category` → `category propose`, needs `category` and
  `description`; `schema` → `schema propose`, needs `section` and `text`,
  handed over on stdin; `persona` → `persona propose`, needs `changeset`,
  the JSON of amendment AH, on stdin). Data is keyed by kind
  (`data.category`, `data.schema`, `data.persona`). `review_queue` lists
  every pending item in three read steps: `review list` (`data.review`:
  pending pages and the open persona changeset, each row with its `kind`),
  `category proposals --status open` (`data.categories`) and `schema
  proposals --status open` (`data.schema`). `decide` (`kind`: `page` |
  `persona` → `review approve|reject`; `category` → `category
  approve|reject`; `schema` → `schema approve|reject`; `decision`:
  `approve` | `reject`, and `withdraw` since amendment AX; `id`; `reason`, passed as `--note` on reject and
  ignored on approve) returns the command's data as `data.decision`.
  Rejecting a persona changeset without a reason is the CLI's
  `reason-required` (exit 1); an item already decided is exit 3, a success
  over MCP. **`decidedVia`.** Every approve and reject — `review`,
  `category` and `schema`, not only the persona changeset of AH — now adds
  `decidedVia=cli|mcp` to its audit line, next to `via=` (the transport and
  token flag of AE). It is derived from the invocation origin the host
  passes into `App.Main`, never from a tool argument, so a client cannot
  claim to be the CLI; persona auto-accept (amendment AM) writes
  `decidedVia=auto-accept`.

## Appendix R — MCP ingest tools amendment (2026-11-13)

- **AP. MCP ingest tools.** (issue #57, decision #30 "Ingest") Over MCP,
  `ingest_source` replaces `source add` and `source scan`. **Inbox.** The
  upload lands at `<inboxRoot>/<category>/<filename>`: one directory per
  category, the amendment T inbox shape. `inboxRoot` is server config, set
  like the vault binding with `wiki mcp --inbox-root <dir>` or
  `WIKI_MCP_INBOX_ROOT` (the flag wins), resolved to an absolute path at
  startup; a root that overlaps the vault refuses to start
  (`inbox-in-vault`, exit 1). No tool argument names a directory: `category`
  must be kebab-case and `filename` a plain file name (no separators, no
  leading dot, no Windows-reserved characters or device names). **Upload.**
  The content is a base64 string argument; `--max-upload-bytes` /
  `WIKI_MCP_MAX_UPLOAD_BYTES` (default 10 485 760) caps the decoded size and
  is the limit the HTTP transport's `upload-too-large` reuses. The write is
  atomic (a dot-prefixed temp file renamed into place, so a concurrent scan
  never sees half an upload); re-uploading a filename replaces the inbox
  copy, which is harmless because registered content lives in `raw/`.
  Refusals of the tool's own checks (`inbox-not-configured`,
  `invalid-category-id`, `invalid-filename`, `invalid-upload`,
  `upload-too-large`) are failure results with `exitCode: 1`, like a
  command's validation failure, and write nothing. **Steps.** After landing:
  `source scan <inboxRoot>/<category> --category <category>` (`data.scan`,
  every file's outcome; content is hashed and deduplicated, so the same
  content again reports `skipped-duplicate` with the existing id), then
  `ingest resume` for each source the scan registered and for the upload's
  own source when it was a duplicate (`data.plans`, always an array).
  `data.upload` carries the landed path, size, and the upload's `outcome`
  and `sourceId`. With `categoryDescription` (and optional
  `categoryRationale`) and a category that does not exist, the tool runs
  `category list` and `category propose` instead of the scan
  (`data.categoryProposal`); the upload waits in the inbox, and calling
  `ingest_source` again after the proposal is approved registers it.
  **`continue_ingest`** (`action` = `status` | `resume` | `advance`) wraps
  `ingest status`, `ingest resume` and `ingest advance`; `advance` is
  followed by `ingest resume`, so the result always holds the next step.

## Appendix S — Onboarding interview amendment (2026-11-13)

- **AQ. The onboarding interview: `persona interview guide|record`, interview transcripts and owner-stated evidence.** (issue #53, decided in #40, ADR 0001) An external agent conducts the interview; the CLI stays deterministic and only serves the guide and records what was said. **Guide.** `wiki persona interview guide` (read) prints the versioned **interview guide** shipped with the binary (starter questions per persona section plus the rules: record word for word, never paraphrase, never suggest an answer; follow-ups allowed) as `{source: "shipped", version: "1", text}`, or, when the vault holds `persona/interview-guide.md`, that file as `{source: "vault", version: "sha256:<hex>", path, text}`. **Record.** `wiki persona interview record --section <values|principles|tone-of-voice|boundaries> [--question "…"] [--answer "…" | --stdin | --body-file <p>] [--transcript <id>]` appends one entry to an **interview transcript**. Without `--answer` the answer is read from stdin or `--body-file`, byte for byte (a trailing newline included). Without `--transcript` it starts a new transcript `persona/interviews/<yyyy-mm-dd>.md` (UTC date), then `<date>-v2.md`, `-v3` and so on for later sessions that day, with no cap, and returns its id; with one it appends. A dictated line is an entry without `--question`. Each entry is `## a<n>` (its anchor) with `section`, `guide` (the shipped version or `sha256:<hex>` of the override), `recorded` (UTC) and `recordedVia: cli|mcp` (plus `transport: stdio|http` and, over HTTP, `token: true|false`), then the question and answer as Markdown blockquotes, so nothing the owner says can be mistaken for transcript structure and it decodes back exactly. The result is `{transcript, path, anchor, created, section, guide, recordedVia, answerHash}`; errors: `invalid-persona-section`, `empty-answer`, `invalid-transcript`, `not-found` (exit 1), `transcript-finished` (exit 3, below; exit 1 since amendment AT). Audit: `persona.interview.record | persona/interviews/<id>.md#a<n> | section=… | guide=… | recordedVia=… | answer-hash=<sha256> [| created=true]`. **Not a knowledge page.** A transcript has no page schema and lives outside `wiki/`, so it never appears in `search`, `index.md`, `page list` or lint; it reads as plain Markdown in Obsidian. **Append only.** The CLI only appends entries and never rewrites one, so an interrupted interview keeps what was said and a rejected changeset removes nothing. A transcript starts with `persona: candidate` in its frontmatter; a distillation pass finishes it (below), after which `record --transcript <id>` is refused with `transcript-finished` and a new transcript must be started. The owner may edit or delete a transcript by hand. **Distillation.** `persona distill` gains `transcripts: [{id, path, entries: [{anchor, section, question?, answer, hash}]}]`, the transcripts still flagged. `persona propose` accepts transcript ids (or paths) in `considered`, and owner-stated evidence `{"kind": "owner-stated", "path": "<transcript id or path>", "anchor": "a<n>"}`, which the CLI resolves to `{kind, path: persona/interviews/<id>.md, anchor, hash}` where `hash` is the SHA-256 of that one answer (LF line endings); an unknown transcript or anchor is `not-found`. The pass clears the flag on every considered and every cited transcript by dropping the `persona: candidate` line only, so no answer hash changes; `cleared` lists their ids next to page ids. Owner-stated text alone supports any line and is the only support for tone of voice (amendment AH). **Staleness** (extends amendment AN). Owner-stated evidence is stale when its answer no longer hashes to the recorded value (`changed`), its anchor is no longer in the transcript (`gone`), or the transcript was deleted (`retracted`: deleting it takes back everything in it). Editing one answer makes only the lines resting on that answer stale. `recheck` evidence gains `kind` and `anchor`, `page` and `slug` are null for owner-stated evidence. The MCP tool `record_owner_statement` wraps `record` (#59, amendment AR). **Risk, named once:** transcripts are accepted from any channel and `recordedVia` is recorded; with auto-accept or agent approval over MCP an agent could invent the owner's answers and have them adopted without human review. A deployment can narrow the recording tool away (amendment AG).

## Appendix T — MCP persona tools amendment (2026-11-13)

- **AR. The persona over MCP: `read_persona`, `distill_persona`,
  `record_owner_statement`.** (issue #59, decisions #30 "Catalogue" and #40
  "Surface") `read_persona` (read-only) runs `persona read` (`data.persona`)
  and, with `includeGuide: true`, `persona interview guide` (`data.guide`),
  so an agent can read the persona and the interview guide in one call
  before running the onboarding interview. `distill_persona` (read-only)
  runs `persona distill` (`data.distill`): the current persona, candidate
  pages, candidate transcripts, the re-check lines and any pending
  changeset; it clears nothing. The pass's changeset is filed with
  `propose_change` `kind: persona` (amendment AO); there is no separate
  persona propose tool. `record_owner_statement` (`section`: `values` |
  `principles` | `tone-of-voice` | `boundaries`, an enum, so another value is
  `InvalidParams`; `answer`, required; `question` and `transcript`,
  optional, a blank value meaning omitted) runs `persona interview record
  --stdin` with the answer on stdin, so it reaches the transcript byte for
  byte (`data.record`). Without `transcript` it starts a new transcript and
  returns its id; the agent passes that id to append the rest of the
  interview. No argument says how the answer was recorded: `recordedVia:
  mcp`, `transport` and (over HTTP) `token` come from the server's
  invocation origin, as `decidedVia` does (amendment AO). The trust risk is
  the one named in amendment AQ; a deployment that does not want agents
  recording owner statements excludes the tool (amendment AG).

## Appendix U — MCP HTTP transport amendment (2026-11-13)

- **AS. `wiki mcp --http`: streamable HTTP.** (issue #61; decisions #29, #34,
  #30 "Errors") The same server, tools, argument guard, narrowing (AG) and
  inbox (AP) as stdio, served over streamable HTTP from the same binary:
  ASP.NET Core's slim builder (AOT-clean, no TLS, no HTTP/3), the SDK's
  transport in **stateless** mode, endpoint `/mcp`, running until the process
  is stopped. **Listen:** `--listen <url>` / `WIKI_MCP_LISTEN`, default
  `http://127.0.0.1:8765`; plain `http://host:port` only (`invalid-listen-url`,
  exit 1), TLS belongs on a reverse proxy; port 0 picks a free port, and the
  one line the server prints (not with `--json`) names the endpoint.
  **Token:** one optional bearer token, `--token` / `WIKI_MCP_TOKEN` (the env
  var is preferred; argv is visible to other users). Not stored in the vault,
  no scopes, no client identity (#34). Compared in constant time (both sides
  SHA-256 hashed, then a fixed-time compare). **Hosts:** `--allowed-hosts
  <name,...>` / `WIKI_MCP_ALLOWED_HOSTS` (comma-separated or repeated; the
  flag replaces the env var), default loopback only (`localhost`,
  `127.0.0.1`, `[::1]`), matched on the Host header without its port; `*`
  allows any host and gives up DNS-rebinding protection, an explicit opt-in.
  No CORS headers are sent. **Body limit:** twice `--max-upload-bytes` plus
  64 KiB. A body without a `Content-Length` is read up to that limit before
  MCP sees it. **Rejections** come before MCP, in this order: Host, then token,
  then size. Each is RFC 9457 `application/problem+json` with a `code`
  extension: `host-not-allowed` (400, `host`), `unauthorized` (401,
  `WWW-Authenticate: Bearer`), `upload-too-large` (413, `maxBodyBytes`).
  `type` is the code's anchor in the error catalogue, `docs/mcp-http-errors.md`.
  These are the only problem+json bodies. Everything past them follows AF.
  `--listen`, `--token` and `--allowed-hosts` without `--http` refuse to start
  (`http-only-option`, exit 1). **Audit:** every step is `via=http`, or
  `via=http+token` when the server has a token, since every request reaching
  a tool then presented it. **Narrowing:** the stateless transport builds fresh
  server options for each request, so AG's narrowing is a PostConfigure on
  every options instance, not a one-off edit of the singleton.
  **Cancellation:** stateless requests share no session, so a later
  `notifications/cancelled` has nothing to match against. A client cancels by
  abandoning the HTTP request. The server sees it aborted, and the intent
  stops before its next step (AF). **Threads:** tool bodies block their
  thread for each CLI step, vault-busy waits included. Each tool call
  therefore runs on a dedicated thread, so concurrent calls waiting on the
  lock cannot starve the thread pool that Kestrel needs to answer requests.
  (How many run at once is capped since amendment BA; that the HTTP server
  needs a supervisor is amendment BB.)

## Appendix V — Code review amendments (2026-11-13)

Corrections from the review of the MCP, persona and audit work (issues
#42–#62) against spec issue #41.

- **AT. Recording into a finished transcript is exit 1, not exit 3.**
  Amendment AQ made `persona interview record --transcript <id>` on a
  finished transcript `transcript-finished`, exit 3. Exit 3 means "already
  done, a no-op", and the MCP adapter (AF) reports it as a success, so
  `record_owner_statement` told the client its answer was recorded while it
  was dropped. Nothing was done here and the answer is lost unless the agent
  records it again, so it is a rejection: still `transcript-finished`, now
  **exit 1**, `isError: true` over MCP. The transcript is unchanged either way.

- **AU. A step that never finished is rolled back; §3 "Forward repair, not
  rollback" holds above the step.** Amendment AI rolls an interrupted CLI step
  back to its journaled before-images when its journal was never committed,
  while §3 said "there is no undo" and story 100 asks the next writer to
  *finish* an interrupted operation. Finishing needs an end state, and a step
  that died mid-write has none on disk: only the command knew what it was
  going to write. The owner kept the rollback (decision D1): the rollback is
  never silent (its own `recover` audit line names the interrupted action and
  when it started), a committed journal is still finished forward, and
  anything ambiguous is `repair-needed`. §3 now says so. Forward repair still
  governs everything larger than one step: steps that completed are never
  undone, `wiki ingest resume` finishes multi-command work, and an MCP intent
  that stops part way keeps its completed steps (`completedSteps`, AF).

- **AV. An endorsed note cites only persona-source categories.** Amendment AB
  flagged a page `persona: candidate` when *at least one* cited source was in
  a persona-source category, and AH accepted such a page as evidence. A page
  that also cites other material carries words the owner never endorsed, and
  the persona must never be inferred from those (glossary "Persona"). Decision
  D2: a page is an endorsed note only when **every** source it cites is in a
  persona-source category (a cited source whose raw file is missing endorses
  nothing, so it disqualifies the page; a page citing nothing is never one).
  The rule is one function used three ways: `page upsert` sets or clears the
  flag by it, `persona propose` rejects other pages as `evidence-not-endorsed`,
  and lint reports evidence from a page that stopped being an endorsed note
  (a non-persona source added, or its category lost `persona-source`) as
  `persona-stale-evidence` with reason `not-endorsed`.

- **AW. The re-check proposal is the lint warning, and lint closes it.** Story
  81 asks lint to "trigger a re-check proposal". Amendment AN implemented that
  as the open `persona-stale-evidence` issue itself, listed by `persona
  distill` under `recheck[]`, rather than a generated changeset; decision D3
  keeps it. So wherever this spec says re-check proposal it means that issue:
  it proposes that the next distillation pass look at the line again, and the
  pass settles it with an ordinary changeset (re-confirm with `text` equal to
  `from`, reword, or remove) that the owner reviews as usual. No changeset is
  ever generated by lint. AN also has lint **resolve** an open
  `persona-stale-evidence` issue once its line is no longer stale; that was not
  asked for but is kept, and it is the one exception to §12's rule that issues
  are resolved by hand. Resolving one by hand dismisses it until the next lint
  finds the line stale again.

- **AX. A pending proposal can be withdrawn, with a reason, on the record.**
  Story 88 wants rejected *and withdrawn* proposals logged with their reasons,
  and the issue's audit section lists withdrawn changesets; nothing could
  withdraw one. The proposer now takes a pending proposal back with
  `wiki review withdraw <changeset-id> --reason "…"` (persona changesets),
  `wiki category withdraw <proposal-id> --reason "…"` and `wiki schema withdraw
  <proposal-id> --reason "…"` (Mutate; `--note` is an alias). The reason is
  required (`reason-required`, exit 1); an item that is not open is exit 3
  like any decided item; a page under review has no proposer and is rejected,
  not withdrawn (`not-found`, exit 1). The item's status becomes `withdrawn`
  with the reason as its note, the target file (`PERSONA.md`, `wiki.yaml`,
  `AGENTS.md`) is untouched, `persona/changeset.md` is removed and flags the
  pass cleared stay cleared. Audit: `persona.withdraw | <id> | decidedVia=… |
  reason=…`, and `category.withdraw` / `schema.withdraw` with the same fields
  (plus a `log.md` line for the latter two, like their reject). `--status
  withdrawn` lists them. Over MCP, `decide` takes `decision: "withdraw"` for
  kinds `persona`, `category` and `schema`, passing `reason`.

- **AY. `audit_entry` names the audit line that produced `PERSONA.md`.**
  Amendment AC defines `audit_entry` as "the audit-log entry that produced the
  file", but AH wrote the changeset id, which names the changeset, not the
  entry. It is now the SHA-256 **hash of the `persona.accept` line** (its
  `hash=` field), whether the accept was reviewed or auto-accepted (AM). That
  hash covers the line's timestamp and `prev`, so it exists only once the line
  is built after the command returns: the accept therefore writes `PERSONA.md`
  from the audit step, after building the line and before sealing it into the
  write journal (AI), so the file write is journaled and recovered with the
  rest of the step, and a step completed by the next writer appends exactly
  the line the file names. Lint and the evidence lookup find the accept by
  that hash, in the live log or an archived segment; a file written before
  this amendment holds the changeset id and is still found by its
  `changeset=` field.

- **AZ. Lint flags ids in `PERSONA.md`.** AC requires "no links, no IDs" but
  checked only links, because no id format seemed distinguishable from prose.
  A conservative check now covers the shapes prose does not take, as the new
  error kind `persona-id` (subject `PERSONA.md`, and a `persona-lint`
  rejection at `persona propose`): a ULID (26 Crockford base32 characters with
  a digit — page, source and changeset ids), a hex run of 16 or more with both
  a digit and a letter (hashes), and a vault path to a `.md` file with a
  directory (`wiki/entities/x.md`, `persona/interviews/<id>.md`). Wikilinks are
  `persona-link` already. Not flagged, on purpose: bare slugs (`open-source`
  is also a word), dates, version numbers, short hex like a colour, acronyms,
  and a bare filename such as `README.md`. Only the sections are scanned; the
  frontmatter's `audit_entry` is a hash by design.

- **BA. Concurrent tool calls are capped.** AS gives every tool call a thread
  of its own so calls blocked on the vault lock cannot starve the server, but
  set no bound, so a burst of calls was a burst of threads. `wiki mcp
  --max-concurrent-calls <n>` (else `WIKI_MCP_MAX_CONCURRENT_CALLS`, default
  16) caps the calls running at once on either transport. A call over the cap
  waits for a slot without holding a thread; it is queued, never refused, and
  the server keeps answering other requests while it waits. A call cancelled
  while waiting never runs. A value that is not a positive whole number
  refuses to start (`invalid-max-concurrent-calls`, exit 1).

- **BB. The HTTP server runs under a supervisor.** Story 104 asks the spec to
  require one; AF said only that "a fatal runtime error ends the server". An
  stdio server is restarted by its client, which spawned it. `wiki mcp --http`
  has no such parent: a deployment **must** run it under a supervisor that
  restarts it when it exits with a non-zero code (systemd with
  `Restart=on-failure`, a container with `restart: unless-stopped`, a Windows
  service with recovery actions, or similar). A clean stop (Ctrl+C or SIGTERM)
  exits 0. Startup refusals (exit 1: bad options, an unknown tool name) recur
  on every restart, so a supervisor should rate-limit restarts rather than
  loop. Which supervisor is deployment environment (open question in #41); the
  README shows a systemd unit.

- **BC. A failed command's audit line says whether its change was undone.**
  AE wrote `error=<type>` because a command that throws part way "may have
  written part of a change"; AI then rolled that change back inline, after
  the line was already written, and recorded nothing about it. A crash at the
  same point is audited by the next writer as `recover … outcome=rolled-back
  | files=<n>`, so the same end state had two records, and the `error=` line
  read as if a half change might have landed. The mutation boundary now rolls
  the change back **before** writing the line, and the line carries the
  result ahead of `error=<type>`: `outcome=unchanged` (nothing had been
  written), `outcome=rolled-back | files=<n>` (every touched file put back),
  or `outcome=rollback-pending` (the undo itself failed; the journal stays and
  the next writer rolls back and logs its `recover` line, exactly as after a
  crash). `ValidationException`/`StateConflictException` still get no line.

## Appendix W — Local status dashboard (2026-12-14)

- **BD. Optional read-only status UI.** Section 2 excluded any web UI.
  Checking progress required joining several CLI results by ID, so the
  binary now includes a local view of those reads. `wiki serve [--port N]`
  resolves one vault and prints the URL after binding to `127.0.0.1`.
  The default port 0 lets the OS choose. With `--json` the URL is in
  `data.url`. Ports outside 0–65535 fail with `invalid-port`.
- Overview counts each active source in its current ingest stage or Unknown
  when its ledger entry is absent. Sources includes retractions and shows
  the resume plan, available timestamps, current citations, historical
  touches and related findings. Issues shows open and resolved records.
  Reviews combines pending pages and persona changes with open category
  and schema proposals. No stage indicates agent liveness or failure.
- The host takes no lifetime vault lock. Each GET for data uses the
  CLI read boundary including interrupted-write recovery. The browser
  refreshes every 30 seconds while visible and marks previous results
  stale after a failed refresh. No UI operation mutates content, invokes
  checks or decides reviews. HTTP errors follow the
  [dashboard error catalogue](dashboard-http-errors.md).
