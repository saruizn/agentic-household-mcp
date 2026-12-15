# Testing & Agentic Evaluation Ledger

> **Why this ledger exists:** Traditional test suites verify what engineers *anticipated*. Real LLM agents interacting with an MCP server behave differently — they reuse predictable UUIDs, misread subtle tool semantics, and stress multi-step workflows in ways unit tests rarely model.
>
> Every time a synthetic agentic evaluation or Sentinel finding uncovers a real defect or UX gap, we convert it into a **deterministic automated regression test** in CI so the test pyramid continuously hardens over time.
>
> Detailed per-run reports (metrics, latency spans, root causes, and links to fixes) live in **[`docs/testing-runs/`](testing-runs/)**, one Markdown report per run.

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
| **[Run #1](testing-runs/run-01-sentinel-iso4217.md)** (`Issue #1` → open `PR #2`) | 2026-12-11 | *+10 queued* (`Finance`) | — | — | — | *(57 w/ PR #2)* | ISO-4217 currency edge cases (`"123"`, `"€€€"`, `" eur "`) in `configure_finance_workspace` (`ConfigureFinanceWorkspaceValidatorTests.cs`). |
| **[Run #2](testing-runs/run-02-hydrogen-initial-telemetry.md)** (`fix/idempotency-actor-scope`, `4bb9bbf`) | 2026-12-11 | **27** (`8` / `8` / `11`) | **7** | **6** | **8** | **48** | **Critical cross-tenant security bug:** LLM reused deterministic `idempotencyKey` across distinct users; scoped `idempotency_records` by `ActorUserId` + EF migrations + isolation test. |
| **[Run #2](testing-runs/run-02-hydrogen-initial-telemetry.md)** (`fix/shared-pool-tool-ux`, `937c0ac`) | 2026-12-11 | **28** (`8` / `8` / `12`) | **7** | **6** | **8** | **49** | **Agentic UX ambiguity:** `SHARED_POOL` payer + `EQUAL` line generated pool-reimbursement debt; clarified MCP tool descriptions + added actionable Part-3 warning + unit test. |
| **Security & Reliability Audit (Pass 1)** (`fix/gateway-security-and-routing`, `fix/atomic-idempotency-and-messaging`, `1d0381d`) | 2026-12-13 | **29** (`9` / `8` / `12`) | **7** | **6** | **8** | **50** | **Production hardening:** Fail-fast JWT key guard in `Production`, Playground/CORS lock-down, cached MCP tool route registry, atomic `IdempotencyBehavior` transaction boundary, RabbitMQ DLQ bounded retries, PG advisory migration lock, non-root `Dockerfile.host`. |
| **Security & Concurrency Audit (Pass 2)** (`fix/domain-rbac-and-settlement-validation`, `fix/gateway-idempotency-messaging-hardening`) | 2026-12-15 | **32** (`10` / `9` / `13`) | **7** | **6** | **8** | **53** | **Deep RBAC, domain & concurrency hardening:** Closed Core `ADD_OR_UPDATE` role-demotion RBAC bypass, validated replacement settlement accounts, added PostgreSQL concurrent idempotency collision recovery, atomic immutable MCP route snapshots + miss throttling, SHA-256 DLQ fallback keys, outbox retry cap, `/dev/token` rate-limit + Production block, and least-privilege CI permissions. |

> **Current `main` state:** **53** deterministic automated tests (**39** fast Unit + Architecture + **6** Testcontainers Integration + **8** Aspire/Multi-host MCP E2E), compiled with `TreatWarningsAsErrors=true` (**0 warnings, 0 errors**).
> Companion harness (`saruizn/agentic-ops-harness`) adds **27** automated tests (`17` Unit + `3` Architecture + `7` Integration over real SQLite WAL + in-process MCP server).

---

## Index of Evaluation Runs (`docs/testing-runs/`)

| Run | Date (UTC) | Model / Pipeline | Result | Resource-First | 1-Turn Recovery | Total Time (LLM / MCP) | Tokens | Key Outcome |
|---|---|---|---|---:|---:|---|---:|---|
| **[Run #1 — Sentinel ISO-4217 Edge Case](testing-runs/run-01-sentinel-iso4217.md)** | 2026-12-11 | Sentinel + Implementer (`PR #2`) | Issue → PR | — | — | — | — | Caught non-ISO currency edge cases (`"123"`, `"€€€"`); queued **+10 TDD tests** in [PR #2](https://github.com/saruizn/agentic-household-mcp/pull/2). |
| **[Run #2 — Initial Clean Telemetry Run](testing-runs/run-02-hydrogen-initial-telemetry.md)** | 2026-12-11 | `google/gemini-4-hydrogen` (`low`) | `1/4` | `100%` | — | `249.21s` (`242.06s` / `7.00s`) | `188,770` | Uncovered **cross-tenant `idempotencyKey` leak** (`4bb9bbf`) & **`SHARED_POOL` UX ambiguity** (`937c0ac`); added **+2 permanent unit tests**. |
| **[Run #3 — Post-Fix Verification](testing-runs/run-03-hydrogen-post-fix.md)** | 2026-12-11 | `google/gemini-4-hydrogen` (`low`) | `2/4` *(2 YAML bugs)* | `100%` | `100% (1/1)` | `134.21s` (`127.01s` / `7.06s`) | `208,814` | Verified **0 cross-tenant collisions**, `100%` 1-turn recovery, live `ControlPlane HTTP 200` + SRE triage; isolated 2 local YAML typos. |
| **[Run #4 — Aligned Scenarios Verification](testing-runs/run-04-hydrogen-aligned.md)** | 2026-12-11 | `google/gemini-4-hydrogen` (`low`) | `3/4` *(1 Vertex `429`)* | `100%` | `100% (1/1)` | `408.57s` (`394.75s` / `7.81s`) | `160,002` | `couple-shared-pool`, `mixed-ticket-and-void`, and `self-correction` all **PASS** (`405–723 ms` warm MCP); **4/4 scenarios verified live across Runs #3–#4**. |

---

## Adding a New Run

1. Copy [`docs/testing-runs/_template.md`](testing-runs/_template.md) to `docs/testing-runs/run-XX-<slug>.md`.
2. Fill in the model, target commit SHA, per-scenario metrics/latency split, findings, and regression tests added.
3. Add a summary row to the **Index of Evaluation Runs** (and, if new automated tests were added, to the **Automated Test Suite Growth** table above).
