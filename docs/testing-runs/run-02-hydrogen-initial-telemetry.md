# Run #2 — Initial Clean Telemetry Run (`google/gemini-4-hydrogen`)

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** 2026-12-11
- **Target:** Fresh Docker Compose stack (`deploy/compose.preview.yml` — PostgreSQL 16, RabbitMQ 3.13, `Core.Host`, `Finance.Host`, `Gateway`, baseline commit `f5a43d0`)
- **Model:** `google/gemini-4-hydrogen` on Vertex AI (`reasoning_effort: low`)
- **Harness:** `Simulator.Cli` (`feat/simulator-latency-telemetry`, `96b9992`)

---

## Suite Summary & Latency Breakdown
- **Result:** `1/4` passed *(exposed 2 genuine defects in the target MCP server)*
- **Total Wall-Clock Time:** **`249.21 s`** (~4m 09s) · **Total Tokens:** **`188,770`**
  - **LLM Inference Time:** **`242.06 s` (97.1%)** — `0.86 s` to `16.68 s` per reasoning turn
  - **MCP Server Round-Trip Time:** **`7.00 s` (2.8%)** — **`13–150 ms`** per operation once warm
- **Agent Behavioral Quality:** **100% Resource-First** · **0 Confused Tool Calls**

| Scenario | Result | Resource-First | Tool Calls | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Root Cause |
|---|---|---:|---:|---:|---|---:|---|
| `couple-shared-pool-variable-income` | FAIL | Yes | 4 | 0 | `72.66s` / `67.58s` / `5.01s` *(cold start)* | 38,902 | `currency=EUR` (PASS), `sharedPoolBalance=1700` (PASS); `suggestedPaymentPlan.length` was `2` instead of `0` because the LLM chose `splitMode='EQUAL'` instead of `splitMode='SHARED_POOL'` (**Finding B**). |
| `mixed-ticket-and-void` | FAIL | Yes | 3 | 0 | `49.52s` / `49.10s` / **`415ms`** | 35,756 | LLM reused the same deterministic `idempotencyKey` from Scenario 1; server replayed Scenario 1's cached `create_workspace` response across users (**Finding A**). |
| `multiuser-invite-and-archive` | **PASS** | Yes | 7 | 0 | `85.38s` / `84.04s` / **`1.32s`** | 79,262 | Full 2-actor flow (`Ana` + `Luis`): create workspace, invite & claim (`MANAGED → LINKED`), configure `EUR`, 100 EUR hotel expense, archive preserving balance. |
| `self-correction-amount-mismatch` | FAIL | Yes | 3 | 0 | `41.61s` / `41.34s` / **`261ms`** | 34,850 | Blocked by the same cross-user `idempotencyKey` replay on `create_workspace` (**Finding A**), causing `record_expense` to fail with `[FORBIDDEN]`. |

### Warm MCP Server Operation Latencies Observed
- `core://context/me`: **13–52 ms**
- `create_workspace`: **46–158 ms**
- `configure_finance_workspace`: **43–54 ms**
- `record_expense`: **59–79 ms**
- `manage_member_link` (invite + claim): **140–300 ms**
- `upsert_workspace_members` (archive): **104 ms**
- `finance://workspaces/{id}/summary` (Oracle): **19–29 ms**

---

## Real Defects Uncovered & Permanently Locked Down

### Finding A — Cross-Tenant Idempotency Cache Leakage (Critical Security / IDOR)
- **Why standard tests missed it:** Unit and E2E tests generate fresh `Guid.NewGuid()` keys per call. Real LLM agents frequently emit deterministic UUIDs (e.g., `11111111-1111-1111-1111-111111111111`) across independent users and sessions.
- **Root Cause:** `idempotency_records` used unique key `(IdempotencyKey, RequestName)` without `ActorUserId`, allowing User B to receive User A's cached `create_workspace` response.
- **Fix:** Branch `fix/idempotency-actor-scope` (`4bb9bbf`, merged into `main` `79faea8`):
  - Scoped `IIdempotencyStore`, `IdempotencyBehavior`, `IdempotencyRecord`, and `EfIdempotencyStore` by `ICurrentUser.UserId` (`ActorUserId`) with composite unique index `(ActorUserId, IdempotencyKey, RequestName)`.
  - Added EF Core migrations (`ScopeIdempotencyByActorUser`) to both `CoreDbContext` and `FinanceDbContext`.
- **Regression Test Added (+1):** `BuildingBlocks.UnitTests` → `IdempotencyBehaviorShouldIsolateCachedResponsesAcrossDifferentActorsWithSameKey` (`BuildingBlocks.UnitTests`: 7 → **8**).

### Finding B — `SHARED_POOL` Split Mode Ambiguity in MCP Tool UX
- **Why standard tests missed it:** Domain tests explicitly construct `LineSplitMode.SharedPool` vs. `LineSplitMode.Equal`. Under natural-language prompting, the LLM picked `splitMode='EQUAL'`, which models a pool-advanced reimbursable expense rather than a pool-covered expense.
- **Fix:** Branch `fix/shared-pool-tool-ux` (`937c0ac`, merged into `main` `7f14bd1`):
  - Clarified `record_expense` and `manage_recurring_expenses` MCP tool/parameter descriptions in `FinanceMcpPrimitives.cs`.
  - Added a non-blocking Part-3 warning in `RecordExpenseHandler` whenever a `SHARED_POOL`-paid expense uses non-pool line split modes, directing the agent to `void_or_correct_entry`.
- **Regression Test Added (+1):** `Finance.UnitTests` → `RecordExpenseHandlerShouldWarnWhenSharedPoolPaysNonPoolLinesAndNotWarnForSharedPoolLines` (`Finance.UnitTests`: 11 → **12**).
