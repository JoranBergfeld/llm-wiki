# llm-wiki

[![CI](https://github.com/JoranBergfeld/llm-wiki/actions/workflows/ci.yml/badge.svg)](https://github.com/JoranBergfeld/llm-wiki/actions/workflows/ci.yml)

A local, CLI-operated **LLM wiki**: a directory of interlinked markdown files
that an LLM agent builds and maintains from immutable raw sources, and that you
browse in Obsidian.

`wiki` is a single native binary. It is the *only* thing that writes to the
vault.

---

## What is this?

Point an agent at a pile of raw material — meeting transcripts, articles,
papers — and it produces a knowledge base that compounds: one summary page per
source, entity pages for the things worth linking to, concept pages carrying
the cross-source thesis, and an overview tying it together. Everything is plain
markdown with YAML frontmatter and `[[wikilinks]]`, so Obsidian reads it
natively and so do you.

The pattern is Karpathy's
([gist](https://gist.github.com/karpathy/442a6bf555914893e9891c11519de94f)).
This implementation departs from it in one fundamental way:

> **The LLM never touches the filesystem. Every mutation goes through the
> `wiki` CLI, which enforces structure deterministically.**

## Why is it a thing?

Because LLMs drift. Left alone with a filesystem, an agent forgets the
conventions it agreed to three sessions ago, half-finishes a multi-file update
and loses the thread, and invents structure that looks plausible and isn't. The
knowledge base decays exactly as fast as it grows.

Splitting the work along the line each side is actually good at fixes that:

| Actor | Does |
|---|---|
| **LLM agent** | All the semantic work — reading sources, authoring prose, deciding create-vs-update, proposing amendments to its own instructions |
| **CLI** | All the bookkeeping — schema validation, ID assignment, index maintenance, logging, ledger state, lint |
| **Human** | Curates sources, owns the schema and config, approves reviews and amendments |
| **Obsidian** | Read-only viewer, by convention — graph, browse, search |

Concretely, the CLI makes the interesting failure modes either impossible or
detectable:

- **Malformed writes never land.** Frontmatter is a closed schema; unknown
  keys, bad enum values, dangling `[[links]]`, unknown source IDs, duplicate
  titles — all rejected before anything touches disk, with a machine-readable
  error code the agent can act on.
- **Interrupted work is resumable.** Ingest is a state machine per source. A
  fresh session with zero conversation context runs `wiki ingest status`, sees
  what's half-done, and finishes it.
- **Decay is tracked, not silently accumulated.** `wiki lint` files orphans,
  stale summaries and broken links as issues with occurrence counts — and a
  finding that survives several lints is evidence the *instructions* need
  amending, which is its own reviewed workflow.
- **Nothing derived is precious.** `.wiki/` is a cache. `wiki reindex` rebuilds
  it from the markdown alone.
- **Quality is measured, not assumed.** Lint checks the vault's *shape*, so a
  vault of well-linked lorem ipsum would pass it. Alongside it: every full-body
  update reports what it *removed*, so facts cannot quietly evaporate across
  re-integrations; `wiki eval` scores retrieval against your own golden
  questions; and `wiki audit` walks the agent through re-reading a page against
  its sources, cold, to check the claims actually hold.

## Install

Every green push to `main` publishes the same native-AOT build through three
channels. The install script is the one to reach for.

**Script (recommended).** Detects your platform, pulls the matching binary from
the rolling [`latest`](https://github.com/JoranBergfeld/llm-wiki/releases/tag/latest)
prerelease, and drops it in place. Re-run it to update — that is the whole
update story.

```bash
# Linux / macOS
curl -fsSL https://raw.githubusercontent.com/JoranBergfeld/llm-wiki/main/scripts/install.sh | sh
```

```powershell
# Windows
irm https://raw.githubusercontent.com/JoranBergfeld/llm-wiki/main/scripts/install.ps1 | iex
```

It installs to `~/.local/bin` (Unix) or `%LOCALAPPDATA%\Programs\wiki`
(Windows) — override with `WIKI_INSTALL_DIR` — and tells you if that directory
is not on your `PATH`. Set `WIKI_VERSION` to install a tag other than `latest`.

**Manual download.** Take the asset yourself from the same
[`latest`](https://github.com/JoranBergfeld/llm-wiki/releases/tag/latest)
release: native-AOT builds for `linux-x64`, `linux-arm64`, `win-x64` and
`osx-arm64`. Unix targets are `.tar.gz` (containing `wiki`), Windows is `.zip`
(containing `wiki.exe`). No runtime to install; put it on your `PATH`.

Every release carries a `SHA256SUMS` covering all four archives. The install
scripts check it for you; verifying a manual download is two commands:

```bash
curl -fsSLO https://github.com/JoranBergfeld/llm-wiki/releases/download/latest/SHA256SUMS
sha256sum --ignore-missing -c SHA256SUMS
```

```powershell
# PowerShell
(Get-FileHash wiki-win-x64.zip -Algorithm SHA256).Hash -eq
  (Select-String 'wiki-win-x64.zip' SHA256SUMS).Line.Split()[0]
```

That is an integrity check, not a provenance one — it proves the archive is
the one that release published. The link back to source is `wiki --version`,
which reports the commit the binary was built from.

**Container.** A multi-arch image (`linux/amd64`, `linux/arm64`) carrying the
same binary. Mount your vault at `/vault`, which is where `WIKI_VAULT` already
points:

```bash
docker run --rm -v "$PWD:/vault" --user "$(id -u):$(id -g)" \
  ghcr.io/joranbergfeld/llm-wiki:latest lint
```

`:latest` follows `main`; every build is also tagged with its commit SHA.

**.NET global tool.** Published to the GitHub Packages NuGet feed. Two caveats,
so pick this only if you are already in the .NET toolchain: it ships the **IL
build, not the AOT one**, so it needs the **ASP.NET Core runtime** present —
8.0, 9.0 or 10.0, whichever you have; the package carries all three. Every
.NET SDK includes it; a machine with only the base .NET runtime cannot start
`wiki` at all (any command, not just `wiki mcp`, which is what pulls it in).
And GitHub
Packages requires authentication *even for public packages* — you need a PAT
with `read:packages`.

```bash
dotnet nuget add source https://nuget.pkg.github.com/JoranBergfeld/index.json \
  -n llm-wiki -u <your-github-username> -p <your-PAT> --store-password-in-clear-text
dotnet tool install -g LlmWiki.Cli --prerelease
```

**From source** (needs the [.NET 10 SDK](https://dotnet.microsoft.com/download);
one SDK builds every target).
Pick the RID for your machine — CI publishes all four:

```
dotnet publish src/Wiki/Wiki.csproj -c Release -r linux-x64   -o publish
dotnet publish src/Wiki/Wiki.csproj -c Release -r linux-arm64 -o publish
dotnet publish src/Wiki/Wiki.csproj -c Release -r win-x64     -o publish
dotnet publish src/Wiki/Wiki.csproj -c Release -r osx-arm64   -o publish
```

Native AOT cannot cross-compile across operating systems, so build the target
you are on.

## Quickstart

### Check the executable (no vault required)

`wiki --version` (or `wiki.exe --version` on Windows) is standalone executable
metadata. It needs **only `--version`**: no `--vault`, `--json`, `WIKI_VAULT`,
configuration, initialized/readable vault, or policy approval. It returns a
plain-text version and exits 0 without reading, initializing, validating, or
mutating a vault or inbox queue. Combining it with other flags is unsupported.

An unattended Windows inbox processor should check the explicit executable
before vault discovery, accept the plain-text output, and check its exit status:

```powershell
$WikiExe = 'C:\Tools\LLM Wiki\wiki.exe'
$version = & $WikiExe --version
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace("$version")) {
    throw 'wiki version preflight failed'
}

# Only actual vault operations use vault flags and a JSON envelope.
& $WikiExe ingest status --vault 'C:\Vaults\demo' --json
```

Do not run the version output through `ConvertFrom-Json` or require a schema
amendment to permit the check. Explicit `--vault <path>` and `--json`
requirements for agent vault operations do not apply to executable metadata.

**Existing automations need instruction synchronization.** Updating the binary
does not replace installed skill copies, scheduled-task prompts, or an existing
vault's `AGENTS.md`; `wiki init` only scaffolds new vaults. Refresh installed
copies of [the skill](.claude/skills/llm-wiki/SKILL.md) and merge this standalone
version exemption into automation instructions. Have the vault owner merge the
same exemption into existing `AGENTS.md` instructions while preserving local
customizations; agents must not edit vault files directly. No vault edit or
policy approval is a prerequisite for running `--version` itself.

### Create and use a vault

Two things differ between shells: **setting an environment variable**, and
**passing a page body**. Everything else below is identical everywhere.

Point the CLI at a vault — or pass `--vault <path>` on each vault operation, or just
run from inside the vault directory:

```bash
# bash / zsh
export WIKI_VAULT=~/vaults/demo
```

```powershell
# PowerShell (Windows, macOS, Linux)
$env:WIKI_VAULT = "$HOME\vaults\demo"
```

```
:: cmd.exe
set WIKI_VAULT=%USERPROFILE%\vaults\demo
```

`~` is a shell feature, not a CLI one: PowerShell and `cmd.exe` do not expand
it, so write the path out.

Then, in any shell:

```
:: 1. Scaffold a vault. Also a valid Obsidian vault root.
wiki init ./demo --name demo

:: 2. Categories are yours to define. Two ship in the scaffold; add more.
wiki category add paper --description "Research papers and reports"

:: 3. Register a raw source. It is copied into raw/ under a new ULID, hashed,
::    deduped, and entered in the ledger as `registered`.
wiki source add ./notes.md --category article --title "Contoso platform review"
:: → {"ok":true,"data":{"id":"01M05GXZ...","path":"raw/01M05GXZ....md",...}}

:: Or point it at an inbox directory and register everything in one go.
wiki source scan ./inbox --category article --dry-run
```

Now the agent writes pages. **Bodies go in a file, and you pass the path** —
`--body-file` is the portable way to do this, because it takes quoting,
escaping, encoding and length limits out of the hot path entirely. (Write
`summary.md` with whatever your editor or agent uses; it lives outside the
vault and is just input, like the file `source add` takes.)

```
wiki page upsert --type summary --title "Contoso platform review (summary)" --summary "Key takeaways from the Contoso platform review" --sources 01M05GXZ... --tags platform-review,vendor-evaluation --body-file ./summary.md --json
wiki ingest advance 01M05GXZ... --to summarized

wiki page upsert --type entity --title "Contoso" --summary "Platform vendor evaluated in Q2" --sources 01M05GXZ... --tags platform-vendor,vendor-evaluation --body-file ./contoso.md --json
wiki ingest advance 01M05GXZ... --to integrated --touched 01M05GYAD...

wiki lint
wiki ingest advance 01M05GXZ... --to linted
```

Use 2-5 stable, cross-cutting tags per summary, entity, and concept page.
Prefer existing lowercase kebab-case tags from related pages over near-synonyms.
Tags should describe durable topics or domains, not repeat the page type,
title, or source category. On update, pass the complete tag set: `--tags`
replaces the stored tags.

Tags are not required at write time — `wiki lint` files a `missing-tags` issue
for any active, source-backed page without them. That check is advisory like
every other lint finding, so a vault that predates it will file one issue per
untagged page on its next lint. That backlog is the point: work it off through
`wiki issues list --kind missing-tags`, or resolve the issues if you have
decided tags are not for you.

One line each on purpose: line continuations are the third shell-specific
thing (`\` in bash, a backtick in PowerShell, `^` in `cmd.exe`), and the
commands above are the same everywhere without them.

`--stdin` remains fully supported and is the right choice for a one-line body
in bash:

```bash
echo "Contoso shipped a billing engine in Q2." \
  | wiki page upsert --type summary --title "…" --summary "…" --stdin --json
```

In PowerShell that pipe is more awkward than it looks — `echo` is
`Write-Output` and pipes objects rather than bytes, a multi-line body needs a
here-string whose terminator sits at column 0, and `$`, backtick and `"` are
all live characters. Prefer `--body-file` there. Passing both `--stdin` and
`--body-file` is an error (`body-source-conflict`); pick one.

Add `--json` to vault operations for the agent-facing envelope; without it you get
Spectre-rendered human output. Exit codes are identical either way:
`0` success · `1` your input was rejected · `2` environment/IO · `3` state
conflict (idempotent no-op) · `4` a measurement came in under a threshold you
asked for (`wiki eval --fail-under` only) · `5` the vault is busy (`vault-busy`):
another `wiki` command holds it, nothing was changed, retry · `6` the audit
log's chain is broken (`audit-chain-broken`): writes are refused until
`wiki audit reanchor --reason "…"`. An interrupted
write is recovered by the next command; when it cannot be recovered without
guessing, writes fail with `repair-needed` (exit 2) until the journal at
`.wiki/journal` is dealt with by hand. Reads keep working.

Commands take a vault-wide lock (readers share it, writers hold it alone), so
an MCP server and a manual run can work on one vault at once. A command waits
for a busy vault up to `--lock-timeout <seconds>` (or `WIKI_LOCK_TIMEOUT`;
default 10) before failing with exit 5.

Persona changesets wait in `wiki review` by default. Set
`WIKI_PERSONA_AUTO_ACCEPT=1` (for manual runs and the MCP server alike) to accept
a valid changeset as soon as it is proposed; lint still rejects an invalid one,
and the audit log records the accept as `decidedVia=auto-accept`. A pending
changeset (or category or schema proposal) can be taken back with
`wiki review withdraw <id> --reason "…"` (`category withdraw`, `schema withdraw`);
the reason is recorded in the audit log.

### Serving a vault over MCP

`wiki mcp` serves one vault to MCP clients. Over stdio (the default) the
client starts it and restarts it if it dies. `wiki mcp --http` serves
streamable HTTP at `http://127.0.0.1:8765/mcp` until stopped; set
`WIKI_MCP_TOKEN` to require a bearer token and `--allowed-hosts` when it sits
behind a reverse proxy. At most 16 tool calls run at once
(`--max-concurrent-calls <n>` or `WIKI_MCP_MAX_CONCURRENT_CALLS`); further calls
wait their turn.

**The HTTP server needs a supervisor.** Nothing restarts it after a fatal
error, so run it under one that restarts it when it exits non-zero (spec
amendment BB). With systemd:

```ini
[Unit]
Description=llm-wiki MCP server
After=network-online.target

[Service]
ExecStart=/usr/local/bin/wiki mcp --http --vault /srv/vault --listen http://127.0.0.1:8765
Environment=WIKI_MCP_TOKEN=change-me
Restart=on-failure
RestartSec=5
# A startup refusal (bad option, exit 1) recurs on every restart: give up
# after a few tries instead of looping.
StartLimitIntervalSec=60
StartLimitBurst=5

[Install]
WantedBy=multi-user.target
```

In Docker the equivalent is `restart: unless-stopped`; on Windows, a service
with recovery actions. Ctrl+C or SIGTERM stops it cleanly with exit 0.

Then open the vault in Obsidian and look at the graph.

To see what that produces before installing anything, **[docs/example-vault.md](docs/example-vault.md)**
walks through a real one — built from this repository's own documentation, with
the pages, the generated index, the errors the CLI returns when an agent gets
it wrong, and every output pasted as it came back.

### It is the same vault everywhere

The vault is plain markdown with LF line endings and forward-slashed internal
paths, so it is portable across operating systems — keep it in git, on a sync
folder, or on a USB stick and work on it from Windows, macOS and Linux
interchangeably. Obsidian reads it natively on all three, and the CLI writes
UTF-8 regardless of what the surrounding shell's code page happens to be.

### What's on disk afterwards

```
demo/
├── wiki.yaml            # your config: name, categories, review gate, lint thresholds
├── AGENTS.md            # the agent's instructions — conventions + playbooks
├── raw/                 # immutable sources, named by ULID
├── wiki/
│   ├── index.md         # CLI-generated routing catalog
│   ├── log.md           # CLI-generated append-only operation log
│   ├── entities/        # one file per page, by type
│   └── summaries/
└── .wiki/               # derived cache — idmap, ledger, issues, lint (rebuildable)
```

Page directories are created when the first page of that type lands, so a
vault this young has `entities/` and `summaries/` and not yet `concepts/`.
Two more files show up as you go: `wiki/overview.md`, the top-level synthesis,
once the agent writes the `overview` page (it is a singleton at a fixed path,
not scaffolded), and `eval.yaml`, which you write by hand if you want
`wiki eval` to score retrieval against your own golden questions.

`wiki/index.md` is what makes retrieval cheap — the agent routes through it
instead of reading page bodies to find out what's relevant:

```markdown
## Entities
- [[contoso]] — Contoso — Platform vendor evaluated in Q2 (sources: 1)

## Summaries
- [[contoso-platform-review-summary]] — Contoso platform review (summary) — Key takeaways… (sources: 1)
```

## Pointing an agent at it

`wiki init` scaffolds an `AGENTS.md` at the vault root containing the
conventions and the playbooks the agent follows — session start, retrieval,
tool selection, ingest, reflect. Any agent that reads `AGENTS.md` (Claude Code,
among others) picks it up automatically; it needs nothing but the `wiki` binary
on `PATH`.

That file is also the system's only learning surface. The agent can propose
amendments to it (`wiki schema propose --section "<heading>" --body-file <path>`) citing
recurring lint issues; you approve or reject. The agent never edits it directly.

## Check vault status

Run this from the vault directory, or give the vault path explicitly.

```sh
wiki serve --vault /path/to/vault
```

Open the printed local URL. Select a stage to see its active sources, then a
source to see the next requirement, citing pages and related open issues.
The Sources view also lists retractions. Issues includes resolved findings.
Reviews shows pending pages, persona changes and category or schema proposals.

The dashboard refreshes every 30 seconds while visible. **Refresh** requests a
fresh snapshot immediately. If a read fails, the last successful data stays
visible with a warning. A source at **Registered** may simply be waiting for
an agent. The ledger records progress and expected artifacts. It cannot tell
whether an agent is currently working or why it stopped. **Linted** means the
ingest reached its final stage. Check Issues separately for outstanding findings.

The server uses an available port on `127.0.0.1`. Use `--port 8080` for a fixed
port or `--json` to read the URL from `data.url`. Press Ctrl+C to stop it.
The UI is read-only and requires no separate installation. Local processes
can read the dashboard, including proposal text and diffs, without signing in.

## Commands

| Group | Commands |
|---|---|
| Vault | `init` · `reindex` |
| Dashboard | `serve [--port <port>]` |
| Categories | `category add\|list\|propose\|proposals\|approve\|reject\|withdraw` |
| Sources | `source add\|scan\|list\|show\|impact\|retract` |
| Ingest | `ingest status\|advance\|resume` |
| Pages | `page upsert\|show\|list\|rename\|set-status\|backlinks` |
| Retrieval | `search` · `index show` |
| Health | `lint` · `issues list\|show\|resolve` · `links check` |
| Quality | `eval` · `audit [--deep]` · `audit next\|record\|list\|reanchor` |
| Review | `review list\|approve\|reject\|withdraw` |
| Reflect | `schema propose\|proposals\|approve\|reject\|withdraw` |
| Persona | `persona read\|distill\|propose`, `persona interview guide\|record` |
| MCP server | `mcp [--http]` |

`wiki <group> --help` documents every flag.

## Documentation

- **[Example vault](docs/example-vault.md)** — a real vault built from this
  repo's own docs: the pages, the generated index, what the CLI refuses to
  write, and a rebuild of the derived cache proved byte-identical
- **[Architecture](docs/architecture.md)** — layers, vault layout, the JSON
  contract, why the code looks the way it does
- **[Functional flow](docs/functional-flow.md)** — who does what: ingest,
  review gate, retraction, lint and the reflect loop, with diagrams
- **[Technical flow](docs/technical-flow.md)** — one invocation end to end,
  from `argv` to the bytes on disk, with diagrams
- **[Specification](docs/spec.md)** — the authoritative spec the implementation
  is built against, including the lettered amendments
- **[Contributing](CONTRIBUTING.md)** — build, test, and the conventions this
  repo actually holds itself to

## Licence

MIT — see [LICENSE.md](LICENSE.md).
