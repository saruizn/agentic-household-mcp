# Run #3 — Post-Fix Verification (`google/gemini-4-hydrogen`)

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** 2026-12-11
- **Target:** Rebuilt Docker Compose stack (`main` `8c03399` with `ScopeIdempotencyByActorUser` migrations + `SHARED_POOL` MCP guidance/warning) + live `ControlPlane.Host` (`HTTP 200` report ingest + live Sentinel SRE triage)
- **Model:** `google/gemini-4-hydrogen` on Vertex AI (`reasoning_effort: low`)

---

## Suite Summary & Latency Breakdown
- **Result:** `2/4` passed *(0 server bugs; both failures isolated to local YAML scenario definitions)*
- **Total Wall-Clock Time:** **`134.21 s`** (~2m 14s — **46% faster** than Run #2) · **Total Tokens:** **`208,814`**
  - **LLM Inference Time:** **`127.01 s` (94.6%)**
  - **MCP Server Round-Trip Time:** **`7.06 s` (5.3%)** — warm scenarios completed all MCP calls in **`275 ms` – `1.06 s`**
- **Agent Behavioral Quality:** **100% Resource-First** · **100% 1-Turn Self-Correction (`1/1`)** · **0 Confused Tool Calls** · **0 `[FORBIDDEN]` cross-tenant collisions**

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `couple-shared-pool-variable-income` | FAIL *(YAML prompt)* | Yes | 4 | `0 / 0` | 0 | `45.68s` / `40.51s` / `5.10s` *(cold start)* | 40,440 | `currency=EUR` (PASS), `sharedPoolBalance=1700` (PASS). Local YAML prompt explicitly asked *"repartido al 50% entre Ana y Sergio"* contradicting the `0`-debt oracle; prompt aligned locally for Run #4. |
| `mixed-ticket-and-void` | FAIL *(YAML JSONPath)* | Yes | 4 | `0 / 0` | 0 | `27.11s` / `26.47s` / **`624ms`** | 47,019 | Agent created mixed 75 EUR ticket and voided it (`VOIDED`) with 0 errors (`suggestedPaymentPlan.length == 0` **PASS**). Oracle failed only due to local YAML typo `entries[0].status` instead of `recentExpenses[0].status`; fixed locally. |
| `multiuser-invite-and-archive` | **PASS** | Yes | 6 | `0 / 0` | 0 | `38.57s` / `37.49s` / **`1.06s`** | 77,387 | Clean 2-actor flow (`Ana` + `Luis`): invite, claim (`MANAGED → LINKED`), 100 EUR expense, archive preserving balance. |
| `self-correction-amount-mismatch` | **PASS** | Yes | 4 | **`1 / 1`** | 0 | `22.82s` / `22.53s` / **`275ms`** | 43,968 | Triggered `[EXPENSE_AMOUNT_MISMATCH]` (`41 ms`), self-corrected in 1 turn (`44 ms`), final `suggestedPaymentPlan[0].amount == 45` **PASS**. |

---

## Key Verification Outcomes
- **Security fix verified live:** `ScopeIdempotencyByActorUser` (`4bb9bbf`) completely eliminated cross-actor `create_workspace` collisions across all 4 independent actors (`sim-ana-pool`, `sim-ana-mixed`, `sim-ana-multi`, `sim-ana-recover`).
- **End-to-end Control Plane verified live:** `Simulator.Cli` posted the full report to `ControlPlane.Host` (`HTTP 200`), persisted metrics to SQLite WAL, and triggered real Gemini 4 Hydrogen SRE triage.
- **Zero remaining server bugs:** both non-passing assertions were isolated to the local (gitignored) YAML test definitions (`entries[0].status` → `recentExpenses[0].status`, and contradictory wording in Scenario 1's prompt).
