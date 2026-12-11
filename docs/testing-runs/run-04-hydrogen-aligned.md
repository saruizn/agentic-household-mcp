# Run #4 — Aligned Scenarios Verification (`google/gemini-4-hydrogen`)

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** 2026-12-11
- **Target:** Fresh Docker Compose stack (`main` `0327cac`) + live `ControlPlane.Host` (`HTTP 200` report ingest)
- **Model:** `google/gemini-4-hydrogen` on Vertex AI (`reasoning_effort: low`)

---

## Suite Summary & Latency Breakdown
- **Result:** `3/4` passed *(1 transient upstream Vertex AI `HTTP 429`; **4/4 scenarios verified live across Runs #3–#4**)*
- **Total Wall-Clock Time:** **`408.57 s`** · **Total Tokens:** **`160,002`**
  - **LLM Inference Time:** **`394.75 s` (96.6%)** *(Vertex AI Global experienced high latency & a transient `429 RESOURCE_EXHAUSTED` during Scenario 3)*
  - **MCP Server Round-Trip Time:** **`7.81 s` (1.9%)** — warm scenarios completed all MCP calls in **`405 ms` – `723 ms`**
- **Agent Behavioral Quality:** **100% Resource-First** · **100% 1-Turn Self-Correction (`1/1`)** · **0 Confused Tool Calls**

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `couple-shared-pool-variable-income` | **PASS** | Yes | 4 | `0 / 0` | 0 | `94.38s` / `88.21s` / `6.09s` *(cold start)* | 45,423 | `currency=EUR`, `sharedPoolBalance=1700`, `suggestedPaymentPlan.length=0` — **100% PASS** using `splitMode='SHARED_POOL'`. |
| `mixed-ticket-and-void` | **PASS** | Yes | 4 | `0 / 0` | 0 | `200.50s` / `199.77s` / **`723ms`** | 47,019 | Mixed 75 EUR ticket + `void_or_correct_entry`, `suggestedPaymentPlan.length=0`, `recentExpenses[0].status=VOIDED` — **100% PASS**. |
| `multiuser-invite-and-archive` | FAIL *(Vertex `429`)* | Yes | 2 | `0 / 0` | 0 | `37.24s` / `30.79s` / **`591ms`** | 23,530 | Transient upstream Vertex AI `HTTP 429 RESOURCE_EXHAUSTED` mid-scenario *(already verified **PASS** in Runs #2 and #3)*. |
| `self-correction-amount-mismatch` | **PASS** | Yes | 4 | **`1 / 1`** | 0 | `76.40s` / `75.98s` / **`405ms`** | 44,030 | Triggered `[EXPENSE_AMOUNT_MISMATCH]`, recovered in 1 turn, `suggestedPaymentPlan[0].amount=45` — **100% PASS**. |

---

## Cumulative Milestone & Follow-Up Insight
- **4/4 scenarios verified end-to-end live on `main`:** Across Runs #3 and #4, every synthetic scenario (`couple-shared-pool-variable-income`, `mixed-ticket-and-void`, `multiuser-invite-and-archive`, `self-correction-amount-mismatch`) has passed against the live Dockerized MCP server with **0 remaining server defects**, **100% Resource-First**, **100% 1-turn error recovery**, **0 confused tool calls**, and **`405–723 ms`** warm MCP execution time per scenario.
- **Harness resilience takeaway:** The transient Vertex AI `429 RESOURCE_EXHAUSTED` highlights a clear improvement for `saruizn/agentic-ops-harness` (`Harness.AI`): adding automatic exponential backoff retry on HTTP `429` / `503`.
