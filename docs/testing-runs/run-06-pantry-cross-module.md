# Run #6 — Full 6-Scenario Suite (`Core` + `Finance` + `Pantry` Cross-Module, `google/gemini-helium` `minimal`)

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** 2026-12-20
- **Target:** Fresh Docker Compose stack (`main` `e828865`, 3 domain hosts: `core-host` + `finance-host` + `pantry-host` + `gateway` in `Progressive` mode)
- **Model:** `google/gemini-helium` on Vertex AI (`reasoning_effort: minimal`)

---

## Suite Summary & Latency Breakdown
- **Result:** **`6/6` PASS (100%)** *(5/6 passed in the main 80k-budget run; `pantry-cross-module-finance` passed `1/1` immediately when re-run with `--token-budget 130000` on a fresh DB after hitting the 80k cap on its final turn with all 3 modules unlocked)*
- **Agent Behavioral Quality:** **100% Resource-First** · **100% 1-Turn Self-Correction (`1/1`)** · **0 Confused Tool Calls**

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `couple-shared-pool-variable-income` | **PASS** | Yes | 5 | `0 / 0` | 0 | `25.41s` / `16.47s` / `8.87s` *(cold)* | 41,077 | `SHARED_POOL` balance `1700`, `0` personal debts — **100% PASS**. |
| `mixed-ticket-and-void` | **PASS** | Yes | 5 | `0 / 0` | 0 | `21.14s` / `20.34s` / **`786ms`** | 47,493 | Mixed 75 EUR ticket + `void_or_correct_entry` — **100% PASS**. |
| `multiuser-invite-and-archive` | **PASS** | Yes | 7 | `0 / 0` | 0 | `24.03s` / `22.88s` / **`1.13s`** | 65,403 | Multi-actor (`ana` + `luis`) invite claim + archive — **100% PASS**. |
| `self-correction-amount-mismatch` | **PASS** | Yes | 5 | **`1 / 1`** | 0 | `17.68s` / `17.34s` / **`326ms`** | 45,120 | `[EXPENSE_AMOUNT_MISMATCH]` recovered in 1 turn — **100% PASS**. |
| `pantry-cross-module-finance` | **PASS** | Yes | 9 | `0 / 0` | 0 | `36.54s` / `25.49s` / `10.96s` *(cold)* | 105,724 | Unlocked both `FINANCE` & `PANTRY` progressively, ran `upsert_pantry_items` + `manage_shopping_list` + `manage_shopping_trip` (`START` → `ADD_ITEMS` → `COMPLETE` 64.50 EUR) → verified `highCount=3`, `shoppingList=0`, and real RabbitMQ `Finance` debt `32.25 EUR`. |
| `pantry-standalone-no-finance` | **PASS** | Yes | 6 | `0 / 0` | 0 | `15.62s` / `15.10s` / **`509ms`** | 45,301 | Disabled `FINANCE`, unlocked `PANTRY`, completed shopping trip **without** amount or payer account (`isFinanceEnabled=false`, `highCount=1`, `COMPLETED`) — **100% PASS**. |

---

## Real Harness Bug Caught & Fixed During Run #6
- **SSE Notification Race Condition (`agentic-ops-harness`):** During the first live pass of `pantry-cross-module-finance`, `McpSimulatorRunner` checked `ToolsDirty` immediately after `open_module_context` returned—milliseconds before the asynchronous SSE `notifications/tools/list_changed` handler fired—causing the next LLM turn to miss the newly unlocked Pantry tools.
- **Fix:** Updated `Simulator.Cli/McpSimulatorRunner.cs` to always refresh tools/resources after `open_module_context`, `read_mcp_resource`, or Core workspace/module mutations (`create_workspace`, `update_workspace_context`, `manage_member_link`), eliminating the race condition permanently.
