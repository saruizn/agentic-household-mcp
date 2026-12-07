# Agentic Household MCP

Servidor **MCP (*Model Context Protocol*)** en **.NET** diseñado bajo un enfoque dual **Agent-First** y **AI-First** para la gestión compartida de convivencia, gastos y compras en grupos de $N$ personas (parejas, pisos compartidos, viajes o grupos híbridos).

- **Agent-First (`Humano → Agente → Sistema`):** Sin pantallas CRUD tradicionales ni formularios rígidos. El LLM interpreta el lenguaje natural, resuelve ambigüedades consultando *Resources* pasivos y ejecuta intenciones compuestas sobre *Tools* idempotentes; el backend .NET garantiza aritmética exacta, invariantes de dominio y transacciones atómicas.
- **AI-First:** Arquitectura modular en hosts independientes, límites duros verificados por `NetArchTest`, observabilidad nativa con OpenTelemetry + .NET Aspire y suite de tests piramidal para que agentes de IA desarrollen, validen y depuren de forma autónoma.

---

## Arquitectura del Sistema

```mermaid
flowchart LR
    Client["Cliente MCP / LLM\n(JWT Bearer)"] --> GW["Gateway Host\nYARP + Fachada /mcp + JWT"]

    GW -->|"HTTP /api/core/*\nMCP core:// & tools"| Core["Core Host\n(Espacios, Miembros, Contexto)"]
    GW -->|"HTTP /api/finance/*\nMCP finance:// & tools"| Finance["Finance Host\n(Gastos, Fondo Común, Deudas)"]

    Core --> CoreDB[("PostgreSQL\nCore DB + Outbox")]
    Finance --> FinDB[("PostgreSQL\nFinance DB + Outbox/Inbox")]

    CoreDB -.->|"Publica eventos"| RMQ["RabbitMQ\nEventBus (Contracts)"]
    RMQ -.->|"Consumo idempotente\n(Proyección local)"| FinDB
```

### Principios clave
- **Gateway único (`YARP + /mcp`):** Valida el JWT Bearer en el borde, extrae `UserId` (`sub`) de forma determinista, agrega `tools/list` y `resources/list`, y enruta `tools/call` y `resources/read` al host propietario sin lógica de negocio ni BD propia.
- **Módulos aislados por eventos:** `Core` y `Finance` residen en hosts y `.csproj` separados con bases de datos PostgreSQL independientes. Se comunican exclusivamente de forma asíncrona mediante contratos en `BuildingBlocks.Contracts` sobre RabbitMQ con patrón **Outbox / Inbox** y proyección local en el consumidor.
- **Contratos MCP diseñados para LLMs:** Presupuesto estricto **< 15 tools** (actualmente **9 tools**), separación clara entre *Resources* de lectura pasiva y *Tools* de escritura por lotes con `idempotencyKey` UUID, respuestas uniformes de 3 partes (*Confirmación + diff*, *Desglose*, *Advertencias + estado*) y errores `[ERROR_CODE]` autocorregibles (`isError: true`).

---

## Módulos y Catálogo MCP (MVP1)

### 1. Módulo Core (`Core.*`)
Gestiona espacios de convivencia (`Workspace`), la distinción `User` (cuenta autenticada) vs. `Member` (`LINKED`, `MANAGED`, `ARCHIVED`), gobernanza de roles (`ADMIN`/`MEMBER`), invitaciones (*Claim Member*), activación de módulos y notas de contexto compartido.

| Tipo | Identificador | Propósito |
|---|---|---|
| **Resource** | `core://context/me` | Espacios activos del usuario autenticado, módulos habilitados y `myMemberId` / `myAlias`. |
| **Resource** | `core://workspaces/{workspaceId}` | Configuración del espacio, módulos activos, notas y miembros con roles, estados y alias. |
| **Tool** | `create_workspace` | Crea un espacio, asigna al creador como `ADMIN` y da de alta miembros iniciales en lote. |
| **Tool** | `upsert_workspace_members` | Gestión en lote de miembros (`ADD_OR_UPDATE`, `ARCHIVE`, `CHANGE_ROLE`, `UNLINK_USER`). |
| **Tool** | `manage_member_link` | Genera códigos de invitación (`GENERATE_INVITE`) y los canjea (`CLAIM_INVITE`: `MANAGED → LINKED`). |
| **Tool** | `update_workspace_context` | Activa o desactiva módulos y gestiona notas de contexto compartido del espacio o de miembros. |

### 2. Módulo Contabilidad / Finanzas (`Finance.*`)
Gestiona reglas financieras por espacio (moneda única ISO-4217 y reparto por defecto `EQUAL`/`WEIGHTS`), gastos unificados (1..N pagadores, 1..N líneas para tickets mixtos, `SHARED_POOL` opcional), libro mayor inmutable (*append-only* con `VOIDED` auditado), gastos recurrentes, balances netos de suma cero y plan mínimo de liquidaciones (*min-cash-flow*).

| Tipo | Identificador | Propósito |
|---|---|---|
| **Resource** | `finance://workspaces/{workspaceId}/summary` | Moneda, regla de reparto, saldo de `SHARED_POOL`, balances netos, deudas simplificadas y alertas. |
| **Resource** | `finance://workspaces/{workspaceId}/ledger` | Historial reciente del libro mayor (gastos, liquidaciones, aportaciones, anulaciones) y reglas recurrentes. |
| **Tool** | `configure_finance_workspace` | Define moneda base y pesos/regla de reparto por defecto del espacio. |
| **Tool** | `record_expense` | Registra gastos simples, multipagador, desde `SHARED_POOL` o tickets mixtos por líneas (idempotente). |
| **Tool** | `void_or_correct_entry` | Anula de forma auditada (`VOID`) un movimiento y opcionalmente crea su reemplazo en la misma transacción. |
| **Tool** | `record_settlement` | Registra liquidaciones (`Member → Member`), aportaciones (`Member → SHARED_POOL`) o reembolsos (`SHARED_POOL → Member`). |
| **Tool** | `manage_recurring_expenses` | Crea, actualiza, pausa, reanuda, elimina o ejecuta manualmente vencimientos (`RUN_DUE`) de reglas recurrentes. |

> **Roadmap (Fase 2):** Incorporación del **Módulo 2: Compras y Despensa** (`Pantry.*`) conectado vía evento `ShoppingTripCompleted` → `Finance` para imputar compras automáticamente.

---

## Estrategia de Testing

La suite usa `xUnit` + `Shouldly` / `AwesomeAssertions` y está segmentada por `[Trait("Category", ...)]`:

| Nivel | Categoría | Tecnología | Qué valida |
|---|---|---|---|
| **1. Unit** | `Category=Unit` | xUnit | Invariantes de dominio, redondeo *largest remainder*, máquinas de estado, validators y behaviors del mediador. |
| **2. Architecture** | `Category=Architecture` | `NetArchTest` | Cero dependencias externas en `*.Domain`, cero EF Core en `*.Application`, cero referencias cruzadas entre módulos. |
| **3. Integration** | `Category=Integration` | `Testcontainers` + `WebApplicationFactory` | Migraciones EF Core Code-First sobre PostgreSQL real, `Outbox → RabbitMQ → Inbox` idempotente e `idempotencyKey`. |
| **4. End-to-End** | `Category=E2E` | `Aspire.Hosting.Testing` + `McpClient` | Flujo completo contra `Gateway /mcp` con JWT Bearer: `tools/list`, `resources/list`, llamadas reales y contratos de error. |

```bash
# Compilación estricta (TreatWarningsAsErrors=true)
dotnet build

# Feedback rápido (Unit + Architecture)
dotnet test --filter "Category=Unit|Category=Architecture"

# Tests de integración con PostgreSQL y RabbitMQ reales (requiere Docker)
dotnet test --filter Category=Integration

# Tests End-to-End MCP sobre .NET Aspire (requiere Docker)
dotnet test --filter Category=E2E
```

---

## Cómo Arrancar en Local con .NET Aspire

### Requisitos previos
- **.NET 10 SDK**
- **Docker** (o runtime OCI compatible) para contenedores PostgreSQL, RabbitMQ y Testcontainers.

### Ejecución
```bash
dotnet run --project src/AppHost
```

Al iniciar, **.NET Aspire** levanta automáticamente:
1. Contenedores de **PostgreSQL** (bases aisladas por módulo) y **RabbitMQ**.
2. **Migration & Seed Runner** (aplica migraciones Code-First pendientes y carga un espacio de demo con JWTs de prueba).
3. **Core Host**, **Finance Host** y **Gateway Host** (`/mcp`, YARP y Playground Web).
4. **Aspire Dashboard** con trazas distribuidas OpenTelemetry, logs estructurados, métricas y estado de salud.

En entornos efímeros por Pull Request (GitHub Actions), cada PR despliega además un **Playground Web** conectado a `/mcp` con selector rápido de usuarios demo (`User A` / `User B`), inspector vivo de *Resources* y enlace al dashboard de observabilidad.

---

## Documentación Técnica
- [Especificación funcional y arquitectura viva](docs/project-spec.md)
- [Guía operativa para agentes de IA](AGENTS.md)
- **ADRs (Architecture Decision Records):**
  - [ADR-0001: Gateway único con YARP y fachada `/mcp`](docs/architecture/adr/0001-gateway-yarp-mcp-facade.md)
  - [ADR-0002: Hosts modulares, proyección local y Outbox/Inbox sobre RabbitMQ](docs/architecture/adr/0002-modular-hosts-outbox-rabbitmq.md)
  - [ADR-0003: Mediador custom, contratos MCP uniformes e identidad JWT](docs/architecture/adr/0003-custom-mediator-and-mcp-contracts.md)
  - [ADR-0004: PostgreSQL Code-First, migraciones automáticas y entornos efímeros por PR](docs/architecture/adr/0004-postgresql-code-first-and-ephemeral-envs.md)
