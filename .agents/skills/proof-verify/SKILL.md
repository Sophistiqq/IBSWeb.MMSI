---
name: proof-verify
description: Proof-based verification workflow for IBSWeb (.cs, .cshtml, .js, .css, and MSAP UI). Replaces blind dotnet build checks on Razor views with static JS/MSAP gates, auto-started port 5073 Desktop/Mobile headless browser proofs, and delegated OpenCode free-model review.
---

# Proof-Based Verification

Use this skill after making backend, `.cshtml`, `.js`, `.css`, or MSAP UI changes in IBSWeb to produce concrete runtime, layout, and code-review proof while minimizing primary-agent token usage.

## Why This Exists

- `dotnet build` does not validate inline `<script>` syntax, runtime Razor rendering (`NullReferenceException`, missing partials), AJAX endpoint wiring, CSS/dark-mode styling, or Desktop vs. Mobile layout overflow in `.cshtml` views.
- Self-reviewing large diffs in the primary coding conversation wastes expensive context tokens on checks that deterministic scripts and free external models can perform independently.

## 4-Stage Pipeline

1. **Stage 1 — Deterministic Static & `.cshtml` / MSAP Gate (0 tokens)**
   - Verifies `git diff --check` and `.editorconfig` compliance (UTF-8, LF line endings, final newline).
   - Runs `dotnet build "Integrated Business System.sln" -v minimal` **only** when `.cs`/`.csproj`/`.sln` or Razor C# directives (`@model`, `@inject`, `@using`, `@{`) changed (override with `--force-build` or `--skip-build`).
   - Extracts inline `<script>` blocks from `.cshtml` views (sanitizing Razor `@(...)` expressions) and checks `.js` + inline JS syntax via Node's `vm.Script`.
   - Checks `document.getElementById('...')` literals in changed `.cshtml` views against locally declared IDs.
   - Enforces `MSAP_AGENTS.md` rules, dangling UI route checks, and unprotected MSAP action warnings via **`ibs-tk check --json`** (AST-backed `tree-sitter-javascript` + C#/Razor, immune to comments/strings; falls back automatically to regex checks if `ibs-tk` is not installed).
   - Uses **`ibs-tk impact --json`** to infer affected Stage 2 GET routes even for backend-only edits (services, repositories, controllers) and to surface mapped `Checks/MSAP` commands/playbooks.

2. **Stage 2 — Auto-Started App (Port `5073`) & Dual-Viewport Browser Proof (0 tokens)**
   - Checks `http://localhost:5073/health`. If not running, automatically starts `IBSWeb` on port `5073` (`ASPNETCORE_ENVIRONMENT=Development`) and stops it cleanly on exit.
   - Uses installed Chrome/Edge via `playwright-core` (`channel: "chrome"` / `"msedge"`, no browser binary download required) with a persistent profile at `artifacts/proof-verify/.browser-profile` (verified gitignored via `git check-ignore`).
   - Captures **Desktop (`1440×900`)** and **Mobile (`390×844`)** screenshots (plus `dark` theme Desktop proof for `/MSAP` routes).
   - Traps ASP.NET 500/error pages, uncaught JS exceptions (`pageerror`), `console.error`, failed local network/AJAX calls, broken `<img>` elements, and DOM horizontal overflow (`scrollWidth > innerWidth`).

3. **Stage 3 — Delegated Free-Model Proof Judge (`opencode`)**
   - **Code/Diff Judge:** Runs `opencode run -m opencode/deepseek-v4.1-flash-free` (falling back to `opencode/nemotron-3.5-lightning-free`, `opencode/mimo-v2.6-flash-free`, `opencode/flint-40b-free`) on the filtered diff + Stage 1/2 context + compact `## Architectural Impact (ibs-tk)` section (endpoints, auth gates, `[Tx]`/`[Audit]`/`[PeriodLock]` flags, touched tables, and UI callers when `ibs-tk` is installed).
   - **Visual Layout Judge:** Runs `opencode run -m opencode/nemotron-3.5-super-vl-free` on the captured Desktop and Mobile PNG screenshots to verify visual alignment, mobile responsiveness, and styling.

4. **Stage 4 — Logging Detected Issues & Proofs to Linear (`linear_linear` MCP)**
   - Every run writes `artifacts/proof-verify/latest-linear-payload.json` containing `team` (`IBS-MSAP`), inferred labels (`Validation`, plus `Bug` / `UIAlignment` / `Improvement`), `priority` (`2` High / `3` Medium), `relatedIssueId` (from `--linear-issue` or branch/commit `IBS-\d+`), `suggestedTitle`, `markdownBody`, and `screenshots` (`filename`, `path`, `size`, `contentType`).
   - If `--log-linear` is passed and `LINEAR_API_KEY` is set in the environment, the script posts directly via the Linear GraphQL API. Otherwise, follow the mandatory MCP handoff below when issues are detected or `--log-linear` is requested.

## Mandatory Agent Workflow for Linear Logging (`linear_linear` MCP)

When `latest-linear-payload.json` reports `hasDetectedIssues: true` (or when logging proof to an active Linear issue):

1. Read `artifacts/proof-verify/latest-linear-payload.json`.
2. If `screenshots` is non-empty, upload each relevant Desktop/Mobile PNG sequentially using `linear_linear` `prepare_file_upload` (`filename`, `contentType: "image/png"`, `size`), `PUT` the raw file bytes with the exact signed `uploadRequest.headers` (within 60s), and append the returned Markdown image links to `markdownBody`.
3. **If tied to an active issue (`relatedIssueId`, e.g., `IBS-126`):**
   - Post the proof report and embedded Desktop/Mobile screenshots using `linear_linear` `save_comment` (`issueId`, `body`).
   - If standalone defects were uncovered outside the active issue's scope, create a sub-issue or linked issue via `linear_linear` `save_issue` (`team: "IBS-MSAP"`, `parentId: relatedIssueId`, `title`, `description`, `labels`, `priority`).
4. **If not tied to an existing issue (standalone defects detected):**
   - Check `linear_linear` `list_issues` (`team: "IBS-MSAP"`, `query`) first to avoid creating duplicate issues.
   - Call `linear_linear` `save_issue` (`team: "IBS-MSAP"`, `title: suggestedTitle`, `description: markdownBody`, `labels`, `priority`) and report the created `IBS-XXX` identifier and URL.

## Usage Commands

```powershell
# 1. Standard full proof (auto-detects changed files/routes, starts port 5073 if down, runs Stage 1-3 + emits Linear payload)
node .agents/skills/proof-verify/scripts/proof-verify.mjs

# 2. Verify specific routes and bind Linear payload to an active issue
node .agents/skills/proof-verify/scripts/proof-verify.mjs --urls /MSAP/Billing/Index --linear-issue IBS-126

# 3. Direct API logging when LINEAR_API_KEY is configured in the environment
node .agents/skills/proof-verify/scripts/proof-verify.mjs --log-linear --linear-team IBS-MSAP

# 4. Fast deterministic proof only (Stage 1 + Stage 2 browser capture, 0 LLM tokens)
node .agents/skills/proof-verify/scripts/proof-verify.mjs --skip-ai

# 5. Interactive one-time sign-in to cache auth cookies for protected routes
node .agents/skills/proof-verify/scripts/proof-verify.mjs --interactive-login --urls /MSAP/Billing/Index

# 5b. Idempotently create/sync the MSAP test accounts & UserAccess permissions from artifacts/proof-verify/test-accounts.local.json
node .agents/skills/proof-verify/scripts/seed-test-accounts.mjs

# 6. Interactive 3-tier self-healing automation ("Guided Hands" via Playwright on Chrome/Edge)
node .agents/skills/proof-verify/scripts/guided-hands.mjs --url /MSAP/VesselSchedule/Create --inspect
node .agents/skills/proof-verify/scripts/guided-hands.mjs --steps-file plan.json --account rml1 --no-autostart
node .agents/skills/proof-verify/scripts/guided-hands.mjs --headed --account rml1 --steps-file plan.json                           # visible Chrome/Edge window with live HUD
node .agents/skills/proof-verify/scripts/guided-hands.mjs --trace --account rml1 --steps-file plan.json                            # headless + Playwright trace.zip replay
node .agents/skills/proof-verify/scripts/guided-hands.mjs --playbook schedule/create                                               # single atomic module playbook
node .agents/skills/proof-verify/scripts/guided-hands.mjs --playbook schedule/create,rates/approve,schedule/approve                # mix-and-match module chain (shared vars pipe)
node .agents/skills/proof-verify/scripts/guided-hands.mjs --preset full-cleared                                                    # named preset from playbooks/presets.json
node .agents/skills/proof-verify/scripts/guided-hands.mjs --preset billing-reopen-flow --var billingId=2                           # parameterized edge-case preset
node .agents/skills/proof-verify/scripts/guided-hands.mjs --resume                                                                 # resume from last checkpoint (restores URL & captured vars)
node .agents/skills/proof-verify/scripts/guided-hands.mjs --account rml1 --url /MSAP/AuditTrail --goal "Select COS #14 in Job Order and verify Schedule Revision Diff appears" --save-playbook verify-def05
```

One-time setup (if `.agents/skills/proof-verify/node_modules` is missing): `npm --prefix .agents/skills/proof-verify install`. Uses your already-installed Chrome/Edge—no browser downloads, no Chrome extensions, and no bridge server required.

For unattended login against protected routes without `--interactive-login`, pass `--account <name>` (reads gitignored `artifacts/proof-verify/test-accounts.local.json`), or set `IBS_VERIFY_USER` and `IBS_VERIFY_PASS` (or `--user` and `--pass`).

## Interactive Form Automation ("Guided Hands" — 3-Tier Self-Healing + Playwright)

When a change requires multi-step UI interactions (opening modals, clicking dynamic row buttons, selecting `ModernSelect` / Select2 / cascading AJAX dropdowns, uploading memo files, filling forms, and asserting saved results), use `.agents/skills/proof-verify/scripts/guided-hands.mjs` before escalating to paid/heavy browser agents:

- **3-Tier Zero-Main-Token Self-Healing (`--heal-engine auto|ollama|opencode|off`):**
  - **Tier 0 (Deterministic, 0 tokens, <300ms):** Auto-waits for DOM/AJAX readiness, fast-fails immediately on `/Login`, `/AccessDenied`, HTTP 500, or error SweetAlerts, auto-reauthenticates mid-run when `--account` / credentials are provided, auto-dismisses blocking info/confirm modals, and provides first-class `select` (native + `ModernSelect` + Select2, inside or outside `<form>`) and `upload` (`fixture: "pdf"|"png"` or real file) actions.
  - **Tier 1 (Local Ollama `phi4-mini:latest`, `keep_alive: "15m"`, `num_thread` tuned to physical CPU cores, 0 cloud tokens):** Performs **diff-only form repair** (locking already-valid & overridden fields), compact-schema fuzzy click matching, and bounded step-level micro-recovery (`click_alternative`, `select_option`, `fill_missing_fields`, `dismiss_modal`, `wait_and_retry`).
  - **Tier 2 (Free OpenCode Escalation + Circuit Breaker -> Local Multi-Step Fallback, 0 paid main-model tokens):** Invoked only when Tier 0 + Tier 1 escalate or fail (or in `--goal` mode) using `opencode/deepseek-v4.1-flash-free` -> `nemotron-3.5-lightning-free` -> `mimo-v2.6-flash-free` -> `flint-40b-free`. If OpenCode hits a rate limit or fails once, an in-run circuit breaker trips immediately and routes all remaining multi-step recoveries and `--goal` turns to local Ollama (`phi4-mini:latest`).
  - **Tier 3 (1-Turn Failure Dossier + Checkpoint `--resume`):** Real app bugs fail fast with `failureSnapshot` (URL, title, active Swal, validation errors, visible clickables/fields, PNG screenshot) in `latest-guided-hands.json` and persist step state to `artifacts/proof-verify/last-checkpoint.json` so `--resume` / `--from-step N` continues from the exact failing step.
- **Goal-Driven Playbook Authoring (`--goal "..." --save-playbook <name>`):** Pass a 1-sentence plain-English verification goal so free OpenCode explores the live DOM and compiles the successful trace into a deterministic Tier 0 playbook (0 paid main-model tokens on Run 1; 0 LLM calls of any kind on Run 2+).
- **Self-Updating & Auto-Patching Playbooks (`--playbook` / `--save-playbook`):** Playbooks under `.agents/skills/proof-verify/playbooks/*.json` store `knownFields` + dynamic URL captures (`capture_url` → `{scheduleId}`, `{cosId}`, `{billingId}`, `{collectionId}`) + template variables (`{today}`, `{tomorrow}`, `{rand}`, `--var`). Recovered step patches and drifted fields auto-update on PASS (disable with `--no-update-playbook`) and are always logged in `report.recoveries[]`.
- **Zero-Prerequisite Headless / Headed / Trace Modes (`playwright-core`):** Runs headlessly on your installed Chrome/Edge by default with a persistent profile (`artifacts/proof-verify/.browser-profile`)—no Chrome extension, no bridge daemon, and no *"Allow remote debugging?"* prompt. Pass `--headed` (optionally `--devtools` / `--keep-open`) to watch live with HUD highlights, or `--trace` to record a Playwright `trace.zip` from a headless run.
- **Account Registry & Multi-Role SoD (`--account` / `{ "action": "login", "account": "FINANCE" }`):** Reads gitignored `artifacts/proof-verify/test-accounts.local.json` cleanly without echoing credentials.
- **Post-Playbook DB Integrity Proof (`ibs-tk diag`):** When a playbook passes and captures `{billingId}`, `{cosId}`, `{scheduleId}`, `{collectionId}`, or `{ticketId}`, `guided-hands.mjs` runs read-only `ibs-tk diag <profile> <id> --json` (skip with `--skip-db-diag`; silently skipped if `ibs-tk` or DB is unavailable) and fails the run if any accounting/SalesBook/balance anomaly is flagged.
- **Standalone Checks:** `--inspect` dumps a live page snapshot as JSON (`0` LLM calls); `--benchmark` tests local Ollama latency and JSON schema accuracy without starting the app.

## Model Escalation Ladder

1. **Tier 0 (0 tokens):** Stage 1 static checks + Stage 2 headless Desktop/Mobile DOM proof + Guided Hands deterministic playbooks (`select`, `upload`, `knownFields`, `--resume`).
2. **Tier 1 (Local Ollama — 0 cloud tokens):** `phi4-mini:latest` diff-only form generation/repair, fast bounded step micro-recovery, and circuit-breaker fallback for multi-step recovery & `--goal` mode.
3. **Tier 2 (Free OpenCode models — 0 paid tokens):** `opencode/deepseek-v4.1-flash-free` (fallback: `nemotron-3.5-lightning-free`, `mimo-v2.6-flash-free`, `flint-40b-free`) for diff review, Tier 2 step recovery, and `--goal` playbook authoring; `opencode/nemotron-3.5-super-vl-free` for Desktop & Mobile screenshots.
4. **Tier 3 (Lightweight subagent):** Invoke an Antigravity `flash_lite` / `flash` subagent if deeper multi-file codebase tracing is needed after a Stage 1–3 failure or Failure Dossier.
5. **Tier 4 (Paid / Computer-use, e.g. `jev` or Chrome DevTools MCP):** Escalate only when a bug requires open-ended visual exploration, deep CSS/network/performance profiling, or complex drag/canvas interactions that guided step plans cannot prove.

## Proof Artifacts

Each run writes timestamped proof files and updates the latest summary under gitignored `artifacts/proof-verify/`:

- `artifacts/proof-verify/latest-report.md` — Human-readable pass/fail report across Stages 1–3.
- `artifacts/proof-verify/latest-report.json` — Machine-readable telemetry, DOM audit, and model verdicts.
- `artifacts/proof-verify/latest-linear-payload.json` — Structured Linear issue/comment payload (`IBS-MSAP`) + screenshot upload metadata.
- `artifacts/proof-verify/latest-guided-hands.json` — Latest interactive `guided-hands.mjs` step trace, Ollama latency stats, telemetry, and screenshot paths.
- `artifacts/proof-verify/<timestamp>/*-desktop.png` & `*-mobile.png` — Visual proof screenshots.

## Updating MSAP "What's New" (`MSAP_CHANGELOG.md`)

MSAP's in-app **What's New** modal (`GET /MSAP/Home/WhatsNew` via `MsapChangelogParser`) reads directly from `MSAP_CHANGELOG.md`. After verifying an MSAP change, update `MSAP_CHANGELOG.md` **only** when the change directly affects end users:

- Add a plain-English bullet under the active `## [vX.Y.Z] - YYYY-MM-DD` release heading using `### Added`, `### Changed`, or `### Fixed` and `- **Short title:** Brief explanation for MSAP users.`
- **Skip `MSAP_CHANGELOG.md` completely** for changes that do not affect end users (dead-code cleanup, internal refactors, migrations, performance plumbing, skill/script updates, or non-MSAP IBSWeb/Filpride changes).
- Bump the `## [vX.Y.Z] - YYYY-MM-DD` heading when cutting a new release so signed-in users automatically see the updated popup once on the MSAP Dashboard.
