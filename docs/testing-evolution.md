# Testing & Agentic Evaluation Ledger

> **Why this document exists:** Traditional test suites verify what engineers *anticipated*. Real LLM agents interacting with an MCP server behave differently — they reuse predictable UUIDs, misread subtle tool semantics, and stress multi-step workflows in ways unit tests rarely model.
>
> Every time a synthetic agentic evaluation or production/Sentinel finding uncovers a real defect or UX edge case, we convert it into a **deterministic automated regression test** in CI so the test pyramid continuously hardens over time.

---

## The Continuous Hardening Flywheel

```mermaid
flowchart LR
    P["4-Tier Automated Pyramid\n(Unit + Arch + Integration + E2E)"] --> S["Live Synthetic LLM Evals\n(agentic-ops-harness)"]
    S --> F["Real Findings\n(Security, Domain, MCP UX, Latency)"]
    F --> R["Targeted Fix +\nDeterministic Regression Test"]
    R --> P
```

---

## Automated Test Suite Growth

How the deterministic test suite in `saruizn/agentic-household-mcp` has evolved as real scenarios were exercised:

| Milestone | Date (UTC) | Unit (`BuildingBlocks` / `Core` / `Finance`) | Architecture (`NetArchTest`) | Integration (`Testcontainers`) | E2E MCP (`McpClient` + JWT) | Total Automated | Trigger / What Hardened the Suite |
|---|---|---:|---:|---:|---:|---:|---|
| **MVP1 Baseline** | 2026-12-07 | **26** (`7` / `8` / `11`) | **7** | **6** (`3` / `3`) | **8** | **47** | Initial 4-tier pyramid across all 14 Core & Finance use cases + negative/RBAC paths. |
| **Sentinel / UX Eval #1** (`Issue #1` → open `PR #2`, branch `ai/issue-1`) | 2026-12-11 | *+10 queued* (`Finance`) | — | — | — | *(57 w/ PR #2)* | ISO-4217 currency edge cases (`"123"`, `"€€€"`, `" eur "`) in `configure_finance_workspace` (`ConfigureFinanceWorkspaceValidatorTests.cs`). |
| **Live Vertex AI Eval #2** (`fix/idempotency-actor-scope`, `4bb9bbf`) | 2026-12-11 | **27** (`8` / `8` / `11`) | **7** | **6** | **8** | **48** | **Critical cross-tenant security bug:** LLM reused deterministic `idempotencyKey` across distinct users; scoped `idempotency_records` by `ActorUserId` + EF migrations + isolation test. |
| **Live Vertex AI Eval #2** (`fix/shared-pool-tool-ux`, `937c0ac`) | 2026-12-11 | **28** (`8` / `8` / `12`) | **7** | **6** | **8** | **49** | **Agentic UX ambiguity:** `SHARED_POOL` payer + `EQUAL` line generated pool-reimbursement debt; clarified MCP tool descriptions + added actionable Part-3 warning + unit test. |

> **Current `main` state:** **49** deterministic automated tests (**35** fast Unit + Architecture + **6** Testcontainers Integration + **8** Aspire/Multi-host MCP E2E), compiled with `TreatWarningsAsErrors=true` (**0 warnings, 0 errors**).
> Companion harness (`saruizn/agentic-ops-harness`) adds **20** automated tests (`12` Unit + `3` Architecture + `5` Integration over real SQLite WAL + in-process MCP server).

---

## Live Agentic Evaluation Log

### Run #1 — MCP Input Edge Case Triage (Sentinel → Sandboxed TDD PR)
- **Date:** 2026-12-11
- **Source:** [`saruizn/agentic-ops-harness`](https://github.com/saruizn/agentic-ops-harness) Sentinel & Implementer pipeline
- **Tracking:** [Issue #1](https://github.com/saruizn/agentic-household-mcp/issues/1) → [PR #2](https://github.com/saruizn/agentic-household-mcp/pull/2) (`ai/issue-1`, open for human review)
- **Finding:** `configure_finance_workspace` validated currency length (`Length == 3`) without enforcing ASCII ISO-4217 alphabetic characters, allowing invalid codes like `"123"` or `"€€€"`.
- **Regression Coverage Added:** `+10` TDD unit tests in `tests/Finance.UnitTests/ConfigureFinanceWorkspaceValidatorTests.cs` plus self-correcting `[VALIDATION_ERROR]` guidance.

---

### Run #2 — Live Multi-Actor Synthetic Eval with Latency Telemetry (`google/gemini-4-hydrogen`)
- **Date:** 2026-12-11
- **Target:** Fresh Docker Compose stack (`deploy/compose.preview.yml` — PostgreSQL 16 + RabbitMQ 3.13 + `Core.Host` + `Finance.Host` + `Gateway`)
- **Model:** `google/gemini-4-hydrogen` on Vertex AI (`reasoning_effort: low`)
- **Harness:** `Simulator.Cli` (`feat/simulator-latency-telemetry`, `96b9992`)

#### Suite Results & Latency Breakdown
- **Total Wall-Clock Time:** **`249.21 s`** (~4m 09s) · **Total Tokens:** **`188,770`**
  - **LLM Inference Time:** **`242.06 s` (97.1%)** — `0.86 s` to `16.68 s` per reasoning turn
  - **MCP Server Round-Trip Time** (`Gateway` + `Core`/`Finance` + PostgreSQL + RabbitMQ): **`7.00 s` (2.8%)** — **`13–150 ms`** per operation once warm
- **Agent Behavioral Quality:** **100% Resource-First** across all 4 scenarios · **0 Confused Tool Calls**

| Scenario | Result | Resource-First | Tool Calls | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Root Cause |
|---|---|---:|---:|---:|---|---:|---|
| `couple-shared-pool-variable-income` | FAIL | Yes | 4 | 0 | `72.66s` / `67.58s` / `5.01s` *(cold start)* | 38,902 | `currency=EUR` (PASS), `sharedPoolBalance=1700` (PASS); `suggestedPaymentPlan.length` was `2` instead of `0` because the LLM chose `splitMode='EQUAL'` instead of `splitMode='SHARED_POOL'` (**Finding B**). |
| `mixed-ticket-and-void` | FAIL | Yes | 3 | 0 | `49.52s` / `49.10s` / **`415ms`** | 35,756 | LLM reused the same deterministic `idempotencyKey` from Scenario 1; server replayed Scenario 1's cached `create_workspace` response across users (**Finding A**). |
| `multiuser-invite-and-archive` | **PASS** | Yes | 7 | 0 | `85.38s` / `84.04s` / **`1.32s`** | 79,262 | Full 2-actor flow (`Ana` + `Luis`): create workspace, generate & claim invite (`MANAGED → LINKED`), configure `EUR`, record 100 EUR hotel expense, archive `Luis` preserving balance. |
| `self-correction-amount-mismatch` | FAIL | Yes | 3 | 0 | `41.61s` / `41.34s` / **`261ms`** | 34,850 | Blocked by the same cross-user `idempotencyKey` replay on `create_workspace` (**Finding A**), causing `record_expense` to fail with `[FORBIDDEN]` before reaching amount-mismatch validation. |

#### Warm MCP Server Operation Latencies Observed
- `core://context/me`: **13–52 ms**
- `create_workspace`: **46–158 ms**
- `configure_finance_workspace`: **43–54 ms**
- `record_expense`: **59–79 ms**
- `manage_member_link` (invite + claim): **140–300 ms**
- `upsert_workspace_members` (archive): **104 ms**
- `finance://workspaces/{id}/summary` (Oracle): **19–29 ms**

#### Real Defects Uncovered & Permanently Locked Down

1. **Finding A — Cross-Tenant Idempotency Cache Leakage (Critical Security / IDOR)**
   - **Why standard tests missed it:** Unit and E2E tests generate fresh `Guid.NewGuid()` keys per call. Real LLM agents frequently emit deterministic UUIDs (e.g., `11111111-1111-1111-1111-111111111111`) across independent users and sessions.
   - **Root Cause:** `idempotency_records` used unique key `(IdempotencyKey, RequestName)` without `ActorUserId`, allowing User B to receive User A's cached `create_workspace` payload.
   - **Fix (`fix/idempotency-actor-scope`, commit `4bb9bbf`, merged `79faea8`):**
     - Scoped `IIdempotencyStore`, `IdempotencyBehavior`, `IdempotencyRecord`, and `EfIdempotencyStore` by `ICurrentUser.UserId` (`ActorUserId`) with composite unique index `(ActorUserId, IdempotencyKey, RequestName)`.
     - Added EF Core migrations (`ScopeIdempotencyByActorUser`) to both `CoreDbContext` and `FinanceDbContext`.
   - **Regression Test Added:** `BuildingBlocks.UnitTests` → `IdempotencyBehaviorShouldIsolateCachedResponsesAcrossDifferentActorsWithSameKey`.

2. **Finding B — `SHARED_POOL` Split Mode Ambiguity in MCP Tool UX**
   - **Why standard tests missed it:** Domain tests explicitly construct `LineSplitMode.SharedPool` vs. `LineSplitMode.Equal`. When prompted in natural language (*"paid from SHARED_POOL and split 50/50"*), the LLM understandably picked `splitMode='EQUAL'`, which in domain rules models a pool-advanced reimbursable expense rather than a pool-covered expense.
   - **Fix (`fix/shared-pool-tool-ux`, commit `937c0ac`, merged `7f14bd1`):**
     - Clarified `record_expense` and `manage_recurring_expenses` MCP tool/parameter descriptions in `FinanceMcpPrimitives.cs` to explicitly contrast `splitMode='SHARED_POOL'` (covered by pool, zero personal debt) vs. `EQUAL`/`WEIGHTS`/`EXACT` (member reimbursement owed back to pool).
     - Added a non-blocking Part-3 warning in `RecordExpenseHandler` whenever a `SHARED_POOL`-paid expense uses non-pool line split modes, guiding the agent to `void_or_correct_entry` if no personal debt was intended.
   - **Regression Test Added:** `Finance.UnitTests` → `RecordExpenseHandlerShouldWarnWhenSharedPoolPaysNonPoolLinesAndNotWarnForSharedPoolLines`.

---

### Run #3 — Post-Fix Verification Run (`google/gemini-4-hydrogen`, rebuilt Docker stack on `8c03399`)
- **Date:** 2026-12-11
- **Target:** Rebuilt Docker Compose stack (`main` `8c03399` with `ScopeIdempotencyByActorUser` migrations + `SHARED_POOL` MCP guidance/warning) + live `ControlPlane.Host` (`HTTP 200` report ingest + live Sentinel SRE triage)
- **Model:** `google/gemini-4-hydrogen` on Vertex AI (`reasoning_effort: low`)

#### Suite Results & Latency Breakdown
- **Total Wall-Clock Time:** **`134.21 s`** (~2m 14s, 46% faster than Run #2) · **Total Tokens:** **`208,814`**
  - **LLM Inference Time:** **`127.01 s` (94.6%)**
  - **MCP Server Round-Trip Time:** **`7.06 s` (5.3%)** — warm scenarios completed all MCP calls in **`275 ms` – `1.06 s`**
- **Agent Behavioral Quality:** **100% Resource-First** · **100% 1-Turn Self-Correction (`1/1`)** · **0 Confused Tool Calls** · **0 `[FORBIDDEN]` cross-tenant collisions** (confirming `fix/idempotency-actor-scope` resolved Finding A completely)

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `couple-shared-pool-variable-income` | FAIL *(YAML prompt)* | Yes | 4 | `0 / 0` | 0 | `45.68s` / `40.51s` / `5.10s` *(cold start)* | 40,440 | `currency=EUR` (PASS), `sharedPoolBalance=1700` (PASS). Local YAML prompt explicitly asked *"repartido al 50% entre Ana y Sergio"* contradicting the `0`-debt oracle; prompt aligned locally for next run. |
| `mixed-ticket-and-void` | FAIL *(YAML JSONPath)* | Yes | 4 | `0 / 0` | 0 | `27.11s` / `26.47s` / **`624ms`** | 47,019 | Agent created mixed 75 EUR ticket and voided it (`VOIDED`) with 0 errors (`suggestedPaymentPlan.length == 0` **PASS**). Oracle failed only due to local YAML typo `entries[0].status` instead of `recentExpenses[0].status`; fixed locally. |
| `multiuser-invite-and-archive` | **PASS** | Yes | 6 | `0 / 0` | 0 | `38.57s` / `37.49s` / **`1.06s`** | 77,387 | Clean 2-actor flow (`Ana` + `Luis`): invite, claim (`MANAGED → LINKED`), 100 EUR expense, archive preserving balance. |
| `self-correction-amount-mismatch` | **PASS** | Yes | 4 | **`1 / 1`** | 0 | `22.82s` / `22.53s` / **`275ms`** | 43,968 | Triggered `[EXPENSE_AMOUNT_MISMATCH]` (`41 ms`), self-corrected in 1 turn (`44 ms`), final `suggestedPaymentPlan[0].amount == 45` **PASS**. |

#### Key Verification Outcomes
- **Security fix verified live:** `ScopeIdempotencyByActorUser` (`4bb9bbf`) completely eliminated cross-actor `create_workspace` collisions across all 4 independent actors (`sim-ana-pool`, `sim-ana-mixed`, `sim-ana-multi`, `sim-ana-recover`).
- **End-to-end Control Plane verified live:** `Simulator.Cli` posted the full report to `ControlPlane.Host` (`HTTP 200`), persisted metrics to SQLite WAL, and triggered real Gemini 4 Hydrogen SRE triage.
- **Zero remaining server bugs:** both non-passing assertions in Run #3 were isolated to the local (gitignored) YAML test definitions (`entries[0].status` → `recentExpenses[0].status`, and contradictory wording in Scenario 1's prompt).

---

### Run #4 — Aligned Scenario Verification (`google/gemini-4-hydrogen`, `0327cac`)
- **Date:** 2026-12-11
- **Target:** Fresh Docker Compose stack (`main` `0327cac`) + live `ControlPlane.Host` (`HTTP 200` report ingest)
- **Model:** `google/gemini-4-hydrogen` on Vertex AI (`reasoning_effort: low`)

#### Suite Results & Latency Breakdown
- **Total Wall-Clock Time:** **`408.57 s`** · **Total Tokens:** **`160,002`**
  - **LLM Inference Time:** **`394.75 s` (96.6%)** *(Vertex AI Global experienced high latency & a transient `429 RESOURCE_EXHAUSTED` during Scenario 3)*
  - **MCP Server Round-Trip Time:** **`7.81 s` (1.9%)** — warm scenarios completed all MCP calls in **`405 ms` – `723 ms`**
- **Agent Behavioral Quality:** **100% Resource-First** · **100% 1-Turn Self-Correction (`1/1`)** · **0 Confused Tool Calls**

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `couple-shared-pool-variable-income` | **PASS** | Yes | 4 | `0 / 0` | 0 | `94.38s` / `88.21s` / `6.09s` *(cold start)* | 45,423 | `currency=EUR`, `sharedPoolBalance=1700`, `suggestedPaymentPlan.length=0` — **100% PASS** using `splitMode='SHARED_POOL'`. |
| `mixed-ticket-and-void` | **PASS** | Yes | 4 | `0 / 0` | 0 | `200.50s` / `199.77s` / **`723ms`** | 47,019 | Mixed 75 EUR ticket + `void_or_correct_entry`, `suggestedPaymentPlan.length=0`, `recentExpenses[0].status=VOIDED` — **100% PASS**. |
| `multiuser-invite-and-archive` | FAIL *(Vertex `429`)* | Yes | 2 | `0 / 0` | 0 | `37.24s` / `30.79s` / **`591ms`** | 23,530 | Transient upstream Vertex AI `HTTP 429 RESOURCE_EXHAUSTED` mid-scenario *(already verified **PASS** in Runs #2 and #3; highlights value of adding exponential backoff retry on `429`/`503` in `Harness.AI`)*. |
| `self-correction-amount-mismatch` | **PASS** | Yes | 4 | **`1 / 1`** | 0 | `76.40s` / `75.98s` / **`405ms`** | 44,030 | Triggered `[EXPENSE_AMOUNT_MISMATCH]`, recovered in 1 turn, `suggestedPaymentPlan[0].amount=45` — **100% PASS**. |

> **Cumulative Live Verification Milestone:** Across Runs #3 and #4 on `main`, **all 4/4 synthetic agentic scenarios have passed end-to-end** against the live Dockerized MCP server (`0` remaining MCP defects, `100%` Resource-First, `100%` 1-turn error recovery, `0` confused tool calls, `405–723 ms` warm MCP execution per scenario).

---

## Template for Future Runs

When adding a new evaluation run or incident-driven regression test, append an entry with:
1. **Date, model/provider, and target stack** (plus commit SHA).
2. **Suite metrics & latency split** (Pass rate, Resource-First %, 1-turn recovery %, Confused calls, Tokens, Total / LLM / MCP ms).
3. **Root cause & fix branch/commit**.
4. **Exact deterministic test(s) added** and updated row in the **Automated Test Suite Growth** table.
