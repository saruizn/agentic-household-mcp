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
| **[Run #1](testing-runs/run-01-sentinel-iso4217.md)** (`Issue #1` → `PR #2`, merged `40b5a93`) | 2026-12-11 *(merged 2026-12-15)* | *+10* (`Finance`) | — | — | — | *(+10 TDD)* | ISO-4217 currency edge cases (`"123"`, `"€€€"`, `" eur "`) in `configure_finance_workspace` (`ConfigureFinanceWorkspaceValidatorTests.cs`). |
| **[Run #2](testing-runs/run-02-hydrogen-initial-telemetry.md)** (`fix/idempotency-actor-scope`, `4bb9bbf`) | 2026-12-11 | **27** (`8` / `8` / `11`) | **7** | **6** | **8** | **48** | **Critical cross-tenant security bug:** LLM reused deterministic `idempotencyKey` across distinct users; scoped `idempotency_records` by `ActorUserId` + EF migrations + isolation test. |
| **[Run #2](testing-runs/run-02-hydrogen-initial-telemetry.md)** (`fix/shared-pool-tool-ux`, `937c0ac`) | 2026-12-11 | **28** (`8` / `8` / `12`) | **7** | **6** | **8** | **49** | **Agentic UX ambiguity:** `SHARED_POOL` payer + `EQUAL` line generated pool-reimbursement debt; clarified MCP tool descriptions + added actionable Part-3 warning + unit test. |
| **Security & Reliability Audit (Pass 1)** (`fix/gateway-security-and-routing`, `fix/atomic-idempotency-and-messaging`, `1d0381d`) | 2026-12-13 | **29** (`9` / `8` / `12`) | **7** | **6** | **8** | **50** | **Production hardening:** Fail-fast JWT key guard in `Production`, Playground/CORS lock-down, cached MCP tool route registry, atomic `IdempotencyBehavior` transaction boundary, RabbitMQ DLQ bounded retries, PG advisory migration lock, non-root `Dockerfile.host`. |
| **Security & Concurrency Audit (Pass 2) + PR #2 Merge** (`2ecf2ae`, `f62561b`, `40b5a93`) | 2026-12-15 | **42** (`10` / `9` / `23`) | **7** | **6** | **8** | **63** | **Deep RBAC, domain, concurrency & ISO-4217 hardening:** Closed Core `ADD_OR_UPDATE` role-demotion bypass, validated replacement settlement accounts, PostgreSQL concurrent idempotency collision recovery, atomic MCP route snapshots, SHA-256 DLQ keys, outbox retry cap, `/dev/token` rate-limit + Production block, least-privilege CI permissions, plus merged PR #2 (+10 ISO-4217 TDD tests). |
| **Distributed Consistency & CI Audit (Pass 3–4)** (`9cd160b`, `c408188`) | 2026-12-15 | **47** (`10` / `9` / `28`) | **7** | **6** | **8** | **68** | **CI concurrency & domain parity:** Strict monotonic `EfOutboxWriter` FIFO timestamps + non-clobbering `MemberAddedConsumer`, PostgreSQL `REPEATABLE READ` MVCC read snapshots in `GetFinanceSummaryHandler` / `GetFinanceLedgerHandler`, `char.IsAsciiLetter` domain alignment in `FinanceWorkspaceConfig`, and negative-weight rejection in `SplitCalculator`. |
| **Deep Domain, Security & Messaging Audit (Pass 5)** (`fix/pass5-domain-concurrency-and-resilience`) | 2026-12-15 | **54** (`10` / `12` / `32`) | **7** | **6** | **8** | **75** | **Deep domain & edge resilience:** Strict named-enum validation (`Core` & `Finance`), last-`LINKED`-admin demotion protection, invite revocation on `UnlinkUser`, unified zero-sum `DebtSimplifier` accounting for `SHARED_POOL` & mixed-payer expenses, bounded split weights & recurrence intervals, workspace-scoped idempotency lookup, Outbox exponential backoff + `ChangeTracker.Clear()` + RabbitMQ channel-shutdown reconnect, non-clobbering `WorkspaceCreatedConsumer`, and Gateway YARP edge auth + per-backend MCP discovery fault isolation. |
| **Dynamic MCP Discovery, Segmented Routes & Progressive Disclosure (`ADR-0005`)** (`feat/mcp-dynamic-discovery-and-progressive-disclosure`) | 2026-12-16 | **65** (`11` / `13` / `32` / `9` Gateway) | **7** | **6** | **10** | **88** | **3-layer MCP federation & module catalog:** [`ModuleCatalog`](../src/BuildingBlocks/BuildingBlocks.Contracts/ModuleNames.cs) + Core `availableModules` discovery (`BuildingBlocks.UnitTests` +1, `Core.UnitTests` +1), Gateway route/session/catalog unit tests ([`GatewayDiscoveryUnitTests`](../tests/EndToEnd.Mcp.Tests/GatewayDiscoveryUnitTests.cs) +9), and live Gateway MCP E2E Scenarios 9–10 validating per-user active-module filtering, progressive session unlocking (`open_module_context`, resource read unlock, `notifications/tools/list_changed`), and segmented `/mcp/core` & `/mcp/finance` sub-agent routes (`E2E` +2). |
| **Phase 2 — `Pantry` Module (`Pantry.*` + Live Cross-Module Finance Booking)** (`feat/pantry-module`) | 2026-12-20 | **72** (`11` / `13` / `32` / `7` Pantry / `9` Gateway) | **8** | **9** | **11** | **100** | **Isolated Pantry module:** `HouseholdItem` qualitative stock (`HIGH`/`LOW`/`OUT`/`UNCLEAR`) + shopping list, in-progress/completed `ShoppingTrip`s, `Pantry.UnitTests` (+7, caught real out-of-order per-module timestamp bug), `Architecture.Tests` (+1), `Pantry.IntegrationTests` over PostgreSQL + RabbitMQ Testcontainers (+3), and `Scenario11` E2E (+1) validating `/mcp` progressive disclosure, `/mcp/pantry` segmented route, and real `Pantry` Outbox → RabbitMQ → `Finance` Inbox booking. |

> **Current `main` state:** **100** deterministic automated tests (**80** fast Unit + Architecture + **9** Testcontainers Integration + **11** Aspire/Multi-host MCP E2E), compiled with `TreatWarningsAsErrors=true` (**0 warnings, 0 errors**).
> Companion harness (`saruizn/agentic-ops-harness`) adds **32** automated tests (`21` Unit + `3` Architecture + `8` Integration over real SQLite WAL + in-process MCP server).

---

## Index of Evaluation Runs (`docs/testing-runs/`)

| Run | Date (UTC) | Model / Pipeline | Result | Resource-First | 1-Turn Recovery | Total Time (LLM / MCP) | Tokens | Key Outcome |
|---|---|---|---|---:|---:|---|---:|---|
| **[Run #1 — Sentinel ISO-4217 Edge Case](testing-runs/run-01-sentinel-iso4217.md)** | 2026-12-11 | Sentinel + Implementer (`PR #2`) | Issue → PR | — | — | — | — | Caught non-ISO currency edge cases (`"123"`, `"€€€"`); queued **+10 TDD tests** in [PR #2](https://github.com/saruizn/agentic-household-mcp/pull/2). |
| **[Run #2 — Initial Clean Telemetry Run](testing-runs/run-02-hydrogen-initial-telemetry.md)** | 2026-12-11 | `google/gemini-4-hydrogen` (`low`) | `1/4` | `100%` | — | `249.21s` (`242.06s` / `7.00s`) | `188,770` | Uncovered **cross-tenant `idempotencyKey` leak** (`4bb9bbf`) & **`SHARED_POOL` UX ambiguity** (`937c0ac`); added **+2 permanent unit tests**. |
| **[Run #3 — Post-Fix Verification](testing-runs/run-03-hydrogen-post-fix.md)** | 2026-12-11 | `google/gemini-4-hydrogen` (`low`) | `2/4` *(2 YAML bugs)* | `100%` | `100% (1/1)` | `134.21s` (`127.01s` / `7.06s`) | `208,814` | Verified **0 cross-tenant collisions**, `100%` 1-turn recovery, live `ControlPlane HTTP 200` + SRE triage; isolated 2 local YAML typos. |
| **[Run #4 — Aligned Scenarios Verification](testing-runs/run-04-hydrogen-aligned.md)** | 2026-12-11 | `google/gemini-4-hydrogen` (`low`) | `3/4` *(1 Vertex `429`)* | `100%` | `100% (1/1)` | `408.57s` (`394.75s` / `7.81s`) | `160,002` | `couple-shared-pool`, `mixed-ticket-and-void`, and `self-correction` all **PASS** (`405–723 ms` warm MCP); **4/4 scenarios verified live across Runs #3–#4**. |
| **[Run #5 — Gemini Helium (`minimal`) + Live ADR-0005](testing-runs/run-05-helium-minimal.md)** | 2026-12-20 | `google/gemini-helium` (`minimal`) | **`4/4`** | `100%` | `100% (1/1)` | **`83.58s`** (`73.72s` / `9.62s`) | `198,772` | **4/4 PASS** (`~6.9x` faster LLM vs. Hydrogen `low` on common scenarios); autonomously used `open_module_context` + `notifications/tools/list_changed` (`4 → 5 → 9` tools, **0 confused calls**). |
| **[Run #6 — Full 6-Scenario Suite (`Core` + `Finance` + `Pantry`)](testing-runs/run-06-pantry-cross-module.md)** | 2026-12-20 | `google/gemini-helium` (`minimal`) | **`6/6`** | `100%` | `100% (1/1)` | `140.42s` (`117.62s` / `22.58s`) | `350,118` | **6/6 PASS** across all 3 modules (`Pantry` standalone + live `Pantry` Outbox → RabbitMQ → `Finance` 32.25 EUR booking); caught & fixed SSE catalog-refresh race in `McpSimulatorRunner`. |

---

## Adding a New Run

1. Copy [`docs/testing-runs/_template.md`](testing-runs/_template.md) to `docs/testing-runs/run-XX-<slug>.md`.
2. Fill in the model, target commit SHA, per-scenario metrics/latency split, findings, and regression tests added.
3. Add a summary row to the **Index of Evaluation Runs** (and, if new automated tests were added, to the **Automated Test Suite Growth** table above).
