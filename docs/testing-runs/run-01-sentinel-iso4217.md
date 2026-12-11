# Run #1 — Sentinel ISO-4217 Currency Validation Edge Case

[← Back to Testing & Agentic Evaluation Index](../testing-evolution.md)

- **Date:** 2026-12-11
- **Source:** [`saruizn/agentic-ops-harness`](https://github.com/saruizn/agentic-ops-harness) (Sentinel → Human Approval `ai-fix` → Sandboxed Implementer)
- **Tracking:** [Issue #1](https://github.com/saruizn/agentic-household-mcp/issues/1) → [PR #2](https://github.com/saruizn/agentic-household-mcp/pull/2) (`ai/issue-1`, open for human review)

---

## Finding
`configure_finance_workspace` validated currency string length (`Length == 3`) without verifying ASCII ISO-4217 alphabetic characters, allowing invalid inputs such as `"123"`, `"€€€"`, or untrimmed strings like `" eur "` to bypass validation.

## Fix & Guardrails Verified
- Tightened `ConfigureFinanceWorkspaceValidator` to enforce 3 ASCII uppercase alphabetic letters (`A-Z`) with clear, self-correcting `[VALIDATION_ERROR]` guidance.
- Verified Policy Gate rules: 0 protected paths touched, `dotnet build` with **0 warnings / 0 errors**, left open for human review (*zero auto-merge*).

## Automated Regression Tests Added
- **Project:** `tests/Finance.UnitTests`
- **File:** `ConfigureFinanceWorkspaceValidatorTests.cs` (on PR branch `ai/issue-1`)
- **Tests added:** **+10** deterministic unit tests covering valid ISO codes (`EUR`, `USD`, `GBP`), numeric strings (`123`), symbols (`€€€`), whitespace (`" eur "`), and wrong lengths.
