# Run #5 — Gemini Helium (`minimal`) + Live ADR-0005 Progressive Disclosure

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** 2026-12-20
- **Target:** Fresh Docker Compose stack (`main` `b91f7ac`, `McpFederation:DiscoveryMode = Progressive`)
- **Model:** `google/gemini-helium` on Vertex AI (`reasoning_effort: minimal`)

---

## Suite Summary & Latency Breakdown
- **Result:** **`4/4` PASS (100%)**
- **Total Wall-Clock Time:** **`83.58 s`** · **Total Tokens:** **`198,772`**
  - **LLM Inference Time:** **`73.72 s` (88.2%)** — **~6.9x faster** than `google/gemini-4-hydrogen` (`low`) across the 3 common completed scenarios (`52.55 s` vs. `363.96 s`)
  - **MCP Server Round-Trip Time:** **`9.62 s` (11.5%)** — warm scenarios completed all MCP calls (including dynamic catalog refreshes and `open_module_context`) in **`329 ms` – `1.11 s`**
- **Agent Behavioral Quality:** **100% Resource-First** · **100% 1-Turn Self-Correction (`1/1`)** · **0 Confused Tool Calls**

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `couple-shared-pool-variable-income` | **PASS** | Yes | 5 | `0 / 0` | 0 | `23.82s` / `16.14s` / `7.59s` *(cold start)* | 39,845 | Started at 4 Core tools → refreshed to 5 (`open_module_context`) → unlocked 9 tools → **100% PASS** (`-12.3%` tokens vs. Run #4). |
| `mixed-ticket-and-void` | **PASS** | Yes | 5 | `0 / 0` | 0 | `23.78s` / `23.17s` / **`596ms`** | 48,642 | Unlocked Finance via `open_module_context` (`27ms`) + catalog refresh (`20ms`); mixed 75 EUR ticket + `void_or_correct_entry` — **100% PASS**. |
| `multiuser-invite-and-archive` | **PASS** | Yes | 7 | `0 / 0` | 0 | `22.30s` / `21.17s` / **`1.11s`** | 67,536 | Multi-actor (`ana` + `luis`), invite claim, archive, and dynamic catalog refresh on both sessions — **100% PASS**. |
| `self-correction-amount-mismatch` | **PASS** | Yes | 5 | **`1 / 1`** | 0 | `13.59s` / `13.24s` / **`329ms`** | 42,749 | Unlocked Finance via `open_module_context` (`24ms`), triggered `[EXPENSE_AMOUNT_MISMATCH]`, recovered in 1 turn — **100% PASS**. |

---

## Live Validation of `ADR-0005` Progressive Tool Disclosure
- Across all 4 scenarios, with **zero extra prompting**:
  1. Every fresh actor session (`ana`, `luis`) discovered only the **4 Core tools** initially.
  2. Immediately after creating or joining a workspace with `FINANCE` enabled, the Gateway emitted `notifications/tools/list_changed` + `notifications/resources/list_changed` and `Simulator.Cli` refreshed the catalog to **5 tools** (Core + `open_module_context`) in `10–53 ms`.
  3. `google/gemini-helium` (`minimal`) autonomously invoked `open_module_context` (`20–27 ms` warm), triggering `notifications/tools/list_changed` to unlock all **9 tools** (`18–37 ms`) and completing every scenario with **0 confused calls**.
- **Harness upgrade:** `saruizn/agentic-ops-harness` (`Simulator.Cli/McpSimulatorRunner.cs`) now subscribes to `notifications/tools/list_changed` and `notifications/resources/list_changed` and refreshes `chatOptions.Tools` mid-step automatically.
