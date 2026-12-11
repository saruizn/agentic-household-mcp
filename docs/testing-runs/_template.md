# Run #XX — <Short Title> (`<model-name>`)

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** YYYY-MM-DD
- **Target:** `<stack / environment>` (commit `<sha>`)
- **Model:** `<provider/model>` (`reasoning_effort: <level>`)
- **Harness:** `Simulator.Cli` (commit `<sha>`)

---

## Suite Summary & Latency Breakdown
- **Result:** `X/Y` passed
- **Total Wall-Clock Time:** `0.00 s` · **Total Tokens:** `0`
  - **LLM Inference Time:** `0.00 s` (`0%`)
  - **MCP Server Round-Trip Time:** `0.00 s` (`0%`)
- **Agent Behavioral Quality:** `0%` Resource-First · `0%` 1-Turn Self-Correction · `0` Confused Tool Calls

| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Time (Total / LLM / MCP) | Tokens | Outcome & Notes |
|---|---|---:|---:|---|---:|---|---:|---|
| `<scenario-name>` | PASS/FAIL | Yes/No | 0 | `0 / 0` | 0 | `0s / 0s / 0ms` | 0 | — |

---

## Findings & Fixes
- **Finding:** `<root cause>`
- **Fix:** `<branch / commit>`
- **Automated Regression Tests Added:** `<project> -> <TestName>` (+N tests; update the growth table in `../testing-evolution.md`)
