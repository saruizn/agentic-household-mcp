<div align="center">

# Agentic Household MCP

**An Agent-First, modular .NET 10 MCP server for shared household finance & collaboration — built with isolated hosts, Outbox/Inbox messaging, and strict architectural boundaries.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![CI](https://github.com/saruizn/agentic-household-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/saruizn/agentic-household-mcp/actions/workflows/ci.yml)
[![MCP Tools](https://img.shields.io/badge/MCP_Tools-9_(budget_%3C15)-0EA5E9?style=flat-square)](https://modelcontextprotocol.io/)
[![Tests](https://img.shields.io/badge/Tests-4_Layers_(Unit_%C2%B7_Arch_%C2%B7_Int_%C2%B7_E2E)-22C55E?style=flat-square)](#testing-strategy)
[![Companion Control Plane](https://img.shields.io/badge/Ops_Harness-agentic--ops--harness-18181B?style=flat-square&logo=github)](https://github.com/saruizn/agentic-ops-harness)

</div>

<p align="center">
  <img src="docs/images/playground.png" alt="Agentic Household MCP — Live Web Playground showing JWT actor switching, passive MCP Resources, 9 federated Tools, and 3-part structured responses" width="100%" />
</p>

---

## Why This Project Exists

Most AI demos wrap a CRUD API in a thin prompt. **Agentic Household MCP** explores what happens when you design a real distributed backend **Agent-First** (`Human → Agent → System`) and **AI-First** (structured so autonomous coding agents can safely extend and verify it):

- **Deterministic backend, conversational frontend:** The LLM handles natural language and ambiguity; the `.NET 10` backend guarantees exact cent-level arithmetic (*largest remainder* rounding), append-only auditability (`VOIDED`), idempotency (`idempotencyKey` UUID), and deterministic JWT actor identity (never trusting the LLM to pass `userId`).
- **Strict modular isolation:** `Core` and `Finance` live in separate ASP.NET Core hosts and separate PostgreSQL databases with **zero cross-module `.csproj` references** or synchronous business RPCs — enforced automatically by `NetArchTest`.
- **Designed for LLM ergonomics:** Compact per-session tool budget via 3-layer dynamic discovery (`ADR-0005` — starting with **4 Core tools** + `open_module_context` on `/mcp`, unlocking enabled domain modules progressively with `notifications/tools/list_changed`, plus direct `/mcp/{module}` sub-agent routes), passive **Resources** before writes, uniform **3-part success responses** (*Confirmation + Diff*, *Domain Breakdown*, *Warnings + Summary*), and self-correcting `[ERROR_CODE]` responses (`isError: true`).

---

## System Architecture

```mermaid
flowchart LR
    Client["MCP Client / LLM<br/>(JWT Bearer)"] --> GW["Gateway Host<br/>YARP + Dynamic /mcp & /mcp/{module} + Playground"]

    GW -->|"HTTP /api/core/*<br/>MCP core:// & tools"| Core["Core Host<br/>(Workspaces, Members, Roles, Context)"]
    GW -->|"HTTP /api/finance/*<br/>MCP finance:// & tools"| Finance["Finance Host<br/>(Expenses, Shared Pool, Debt Simplifier)"]

    Core --> CoreDB[("PostgreSQL<br/>coredb + Outbox")]
    Finance --> FinDB[("PostgreSQL<br/>financedb + Outbox/Inbox")]

    CoreDB -.->|"FOR UPDATE SKIP LOCKED"| RMQ["RabbitMQ<br/>BuildingBlocks.Contracts"]
    RMQ -.->|"Idempotent Inbox<br/>(Local Projection)"| FinDB
```

### Core Engineering Highlights
| Area | Implementation |
|---|---|
| **Edge & Federation** | Stateful dynamic `/mcp` facade + segmented `/mcp/{module}` sub-agent routes (`Gateway`), per-user active-module visibility, per-session progressive tool disclosure (`open_module_context` + `notifications/tools|resources/list_changed`), YARP reverse proxy, deterministic `sub` extraction via JWT Bearer, and W3C `traceparent` propagation. |
| **Inter-Module Messaging** | Transactional Outbox (`FOR UPDATE SKIP LOCKED`) → RabbitMQ → Idempotent Inbox + local read projections in `Finance`. |
| **Custom Mediator Pipeline** | `TracingBehavior` → `ValidationBehavior` (FluentValidation) → `IdempotencyBehavior` → `UnitOfWorkBehavior` — zero MediatR dependency. |
| **Financial Integrity** | Exact `decimal`/cent arithmetic, deterministic *largest remainder* split, append-only ledger (`VOIDED`), chronological min-cash-flow debt simplification, and `SHARED_POOL` support for variable-income couples. |
| **Observability & Local Dev** | `.NET Aspire` orchestration with OpenTelemetry traces, metrics, structured logs, and automatic EF Core Code-First migrations. |

---

## MCP Catalog (4 Resources · 9 Tools)

### Module 1 — Core (`Core.*`)
Manages isolated `Workspaces`, `User` vs. `Member` (`LINKED`, `MANAGED`, `ARCHIVED`), role governance (`ADMIN`/`MEMBER`), invite claim flows, module toggles, and shared household context notes.

| Type | Identifier | Responsibility |
|---|---|---|
| **Resource** | `core://context/me` | Authenticated user's active workspaces, enabled modules, `availableModules` catalog, and `myMemberId` / `myAlias`. |
| **Resource** | `core://workspaces/{workspaceId}` | Workspace settings, enabled modules, `availableModules` catalog, shared notes, and full member directory. |
| **Tool** | `create_workspace` | Creates a workspace, assigns creator as `ADMIN`, and batch-registers initial members. |
| **Tool** | `upsert_workspace_members` | Batch member management (`ADD_OR_UPDATE`, `ARCHIVE`, `CHANGE_ROLE`, `UNLINK_USER`). |
| **Tool** | `manage_member_link` | Generates (`GENERATE_INVITE`) and claims (`CLAIM_INVITE`: `MANAGED → LINKED`) invite codes. |
| **Tool** | `update_workspace_context` | Toggles workspace modules and manages workspace/member context notes. |

### Module 2 — Finance (`Finance.*`)
Manages single-currency rules (ISO-4217), default split weights (`EQUAL`/`WEIGHTS`), unified expenses (1..N payers, 1..N mixed-ticket lines, optional `SHARED_POOL`), append-only voids, recurring rules, zero-sum net balances, and simplified payment plans.

| Type | Identifier | Responsibility |
|---|---|---|
| **Resource** | `finance://workspaces/{workspaceId}/summary` | Base currency, split rule, `SHARED_POOL` balance, net balances, and simplified settlement plan. |
| **Resource** | `finance://workspaces/{workspaceId}/ledger` | Append-only ledger history (expenses, settlements, pool top-ups, voids) and recurring rules. |
| **Tool** | `configure_finance_workspace` | Sets base ISO-4217 currency and default split rule/weights (locked once ledger has entries). |
| **Tool** | `record_expense` | Records simple, multi-payer, `SHARED_POOL`, or mixed-ticket expenses idempotently. |
| **Tool** | `void_or_correct_entry` | Audits a `VOID` on any ledger entry and optionally records a replacement atomically. |
| **Tool** | `record_settlement` | Records `Member → Member` settlements, `Member → SHARED_POOL` contributions, or pool refunds. |
| **Tool** | `manage_recurring_expenses` | Creates, updates, pauses, resumes, deletes, or triggers due (`RUN_DUE`) recurring rules. |

### Module 3 — Pantry (`Pantry.*`)
Manages unified household products (`HouseholdItem` with qualitative stock `HIGH`/`LOW`/`OUT`/`UNCLEAR`, `isEssential`, optional `expiresOn`, and shopping list state/notes) and in-progress or completed shopping trips (`ShoppingTrip` → `ShoppingTripItem`) that atomically update pantry stock, clear bought items from the shopping list, and publish `ShoppingTripCompleted` → `Finance` via Outbox/Inbox when `FINANCE` is enabled.

| Type | Identifier | Responsibility |
|---|---|---|
| **Resource** | `pantry://workspaces/{workspaceId}/inventory` | Qualitative pantry inventory, expiration & essential-stock alerts, Finance status, and empty-pantry onboarding hint. |
| **Resource** | `pantry://workspaces/{workspaceId}/shopping` | Active shopping list (`onShoppingList=true` + notes), in-progress trips (`IN_PROGRESS`), and recent trips. |
| **Tool** | `upsert_pantry_items` | Batch create/update/archive household items directly in the pantry (without requiring a shopping trip). |
| **Tool** | `manage_shopping_list` | Batch `ADD`/`REMOVE`/`CLEAR_LIST` on the shopping list (auto-creating missing items as `UNCLEAR`). |
| **Tool** | `manage_shopping_trip` | `START`, `ADD_ITEMS` (removes bought items from list & sets `HIGH` atomically), `COMPLETE` (publishes `ShoppingTripCompleted` → `Finance`), and `CANCEL`. |

> **Gateway Discovery (`ADR-0005`):** On `/mcp` in `Progressive` mode, `Gateway` starts with 4 Core tools + `open_module_context` when dormant enabled modules exist, unlocking `Finance` or `Pantry` on demand with `notifications/tools/list_changed`, alongside direct sub-agent routes `/mcp/core`, `/mcp/finance`, and `/mcp/pantry`.

---

## Live End-to-End Autonomous Ops Example

This repository is monitored and evaluated by the companion repo-agnostic control plane **[`saruizn/agentic-ops-harness`](https://github.com/saruizn/agentic-ops-harness)**:

1. **Detected by MCP Usage Simulator:** [Issue #1](https://github.com/saruizn/agentic-household-mcp/issues/1) — flagged non-ISO currency input edge case (`"€€€"`, `"123"`, `" eur "`) in `configure_finance_workspace` (`from-sentinel`, `mcp-ux`).
2. **Human approval (`ai-fix`) → Sandboxed TDD PR:** [PR #2](https://github.com/saruizn/agentic-household-mcp/pull/2) — added 10 regression unit tests + ISO-4217 validation with self-correcting error guidance, verified by Policy Gate (0 protected paths touched) and merged after human review (*zero auto-merge*).

---

## Testing Strategy & Living Regression Ledger

Strict compilation (`TreatWarningsAsErrors=true`, `Nullable=enable`, `AnalysisLevel=latest-recommended`) backed by a **100-test** 4-tier automated pyramid on `main` (continuously grown from live LLM evaluations — see the **[Testing & Agentic Evaluation Ledger](docs/testing-evolution.md)**):

| Tier | Filter | Tests on `main` | Stack | Coverage |
|---|---|---:|---|---|
| **1. Unit** | `Category=Unit` | **72** | xUnit + Shouldly | Domain invariants across Core, Finance & Pantry (`HouseholdItem`, `ShoppingTrip`, `SHARED_POOL`, RBAC, ISO-4217, out-of-order consumers, *largest remainder* rounding, JWT guards, idempotency, `ModuleCatalog`, and Gateway dynamic discovery). |
| **2. Architecture** | `Category=Architecture` | **8** | `NetArchTest` | Zero infra deps in `*.Domain`, zero EF Core in `*.Application`, zero cross-module references across `Core`, `Finance`, `Pantry`, and `Gateway`. |
| **3. Integration** | `Category=Integration` | **9** | `Testcontainers` + `WebApplicationFactory` | Real PostgreSQL migrations (`coredb`, `financedb`, `pantrydb`), `Outbox → RabbitMQ → Inbox` delivery, idempotency replay. |
| **4. End-to-End MCP** | `Category=E2E` | **11** | Multi-host + `McpClient` + JWT | Full `Gateway /mcp` & `/mcp/{module}` contract across Core, Finance & Pantry, progressive session disclosure (`notifications/tools/list_changed`), and real cross-module `Pantry → RabbitMQ → Finance` booking. |

> **Why live LLM evals matter:** During our first clean multi-actor run with `google/gemini-4-hydrogen`, the simulator exposed a **real cross-tenant `idempotencyKey` collision bug** (LLMs reuse predictable UUIDs across users) and a **`SHARED_POOL` tool-UX ambiguity** — both fixed and permanently locked down as deterministic regression tests. Full latency telemetry (`13–150 ms` warm MCP vs. `97.1%` LLM inference) and test-growth history are tracked in [docs/testing-evolution.md](docs/testing-evolution.md).

```bash
# Strict build (zero warnings allowed)
dotnet build

# Fast feedback (Unit + Architecture)
dotnet test --filter "Category=Unit|Category=Architecture"

# Real PostgreSQL & RabbitMQ integration tests (requires Docker)
dotnet test --filter Category=Integration

# Full MCP End-to-End suite (requires Docker)
dotnet test --filter Category=E2E
```

---

## Quick Start

### Option A — Docker Compose (fastest)
```bash
docker compose -f deploy/compose.preview.yml up -d --build
```
- **Web Playground:** `http://localhost:8080/`
- **MCP Endpoint:** `http://localhost:8080/mcp`
- **Health:** `http://localhost:8080/health`

### Option B — .NET Aspire (full local telemetry dashboard)
```bash
dotnet run --project src/AppHost
```

---

## Architecture Documentation
- [Functional Specification & Living Architecture](docs/project-spec.md)
- [Testing & Agentic Evaluation Ledger](docs/testing-evolution.md) — *automated test growth & live LLM telemetry log*
- [AI Agent Operational Guide (`AGENTS.md`)](AGENTS.md)
- **Architecture Decision Records (ADRs):**
  - [ADR-0001: Single YARP Gateway & Federated `/mcp` Facade](docs/architecture/adr/0001-gateway-yarp-mcp-facade.md)
  - [ADR-0002: Modular Hosts, Local Projections & RabbitMQ Outbox/Inbox](docs/architecture/adr/0002-modular-hosts-outbox-rabbitmq.md)
  - [ADR-0003: Custom Mediator, Uniform MCP Contracts & JWT Identity](docs/architecture/adr/0003-custom-mediator-and-mcp-contracts.md)
  - [ADR-0004: PostgreSQL Code-First, Auto-Migrations & Ephemeral PR Previews](docs/architecture/adr/0004-postgresql-code-first-and-ephemeral-envs.md)
  - [ADR-0005: Dynamic MCP Discovery, Segmented Routes & Progressive Tool Disclosure](docs/architecture/adr/0005-dynamic-mcp-discovery-and-progressive-disclosure.md)
