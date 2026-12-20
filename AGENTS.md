# AGENTS.md — Guía Operativa para Agentes de IA

> Fuente funcional y arquitectónica completa: [docs/project-spec.md](docs/project-spec.md) y ADRs en [docs/architecture/adr/](docs/architecture/adr/).

---

## 1. Mapa del Repositorio y Responsabilidades

| Ruta / Proyecto | Responsabilidad | Restricciones clave |
|---|---|---|
| `src/AppHost` | Orquestación `.NET Aspire` (PostgreSQL, RabbitMQ, Gateway, hosts de dominio, migrations/seed runner). | Solo composición e infraestructura local/entornos. |
| `src/ServiceDefaults` | OpenTelemetry (trazas, métricas, logs), `Microsoft.Extensions.Http.Resilience`, Health Checks. | Compartido por todos los hosts; sin lógica de negocio. |
| `src/BuildingBlocks` | Mediador custom + pipeline behaviors, `Result` / errores `[ERROR_CODE]`, abstracciones Outbox/Inbox, RabbitMQ EventBus, `ICurrentUser` (JWT) y `BuildingBlocks.Contracts` (eventos de integración + `ModuleCatalog`). | Cero lógica de negocio de módulos. |
| `src/Gateway` | Borde HTTP (**YARP** `/api/{modulo}/*`) + **Fachada `/mcp` y rutas segmentadas `/mcp/{modulo}`** (`ADR-0005`: visibilidad por módulos activos del usuario, divulgación progresiva por sesión con `open_module_context` y `notifications/*_list_changed`, validación JWT Bearer, `UserId` desde `sub`, CORS/rate limiting, `traceparent` OTel y Playground Web). | Sin lógica de negocio ni acceso a bases de datos; referencia únicamente `BuildingBlocks.Contracts`. |
| `src/Modules/Core` | Espacios (`Workspace`), `User` vs. `Member` (`LINKED`/`MANAGED`/`ARCHIVED`), roles, invitaciones, módulos activos, catálogo `availableModules` y contexto compartido. 2 Resources + 4 Tools. | BD PostgreSQL propia + Outbox. |
| `src/Modules/Finance` | Moneda única, gastos (1..N pagadores, 1..N líneas, `SHARED_POOL`), libro mayor inmutable (`VOIDED`), balances netos, deuda simplificada, liquidaciones y recurrentes. 2 Resources + 5 Tools. | BD PostgreSQL propia + Outbox/Inbox; proyección local de Core por eventos. |
| `src/Modules/Pantry` | Despensa cualitativa (`HIGH`/`LOW`/`OUT`/`UNCLEAR`), lista de la compra unificada (`HouseholdItem`), caducidades, compras en curso (`ShoppingTrip` → `ShoppingTripItem`) y publicación de `ShoppingTripCompleted` → `Finance`. 2 Resources + 3 Tools. | BD PostgreSQL propia (`pantrydb`) + Outbox/Inbox; proyección local de Core por eventos. |
| `tests/Architecture.Tests` | Reglas `NetArchTest` de aislamiento de capas y módulos. | Debe pasar siempre en verde. |
| `tests/EndToEnd.Mcp.Tests` | Tests reales contra `Gateway /mcp` con `Aspire.Hosting.Testing` + `McpClient` + JWT Bearer. | Valida contratos MCP completos. |

### Capas internas de cada módulo (`Core.*`, `Finance.*`)
Cada módulo se divide en **4 `.csproj` separados** + tests:
- `*.Domain`: Entidades, Value Objects, invariantes puras, eventos de dominio. **Cero dependencias externas.**
- `*.Application`: *Vertical Slices* en `Features/<CasoDeUso>/` (`Command`/`Query`, `Validator`, `Handler`, `Response`) + Mediador custom. **Sin EF Core.**
- `*.Infrastructure`: `DbContext` EF Core (Code-First + migraciones), `Outbox`/`Inbox`, RabbitMQ, telemetría.
- `*.Host`: Endpoints internos ASP.NET Core + definición de Tools/Resources MCP.
- `*.UnitTests` / `*.IntegrationTests`: Tests unitarios y de integración por host.

---

## 2. Comandos de Compilación y Testing

Ejecutar desde la raíz del repositorio:

```bash
# Compilar toda la solución (TreatWarningsAsErrors=true)
dotnet build

# Feedback rápido: tests unitarios y de arquitectura
dotnet test --filter "Category=Unit|Category=Architecture"

# Tests de integración por host (requiere Docker para Testcontainers)
dotnet test --filter Category=Integration

# Tests End-to-End MCP sobre Aspire (requiere Docker)
dotnet test --filter Category=E2E
```

---

## 3. Reglas Inviolables

1. **Cero referencias cruzadas entre módulos:** `Core.*` y `Finance.*` (y futuros módulos) **nunca** se referencian por `.csproj` ni se llaman por HTTP síncrono para lógica de negocio. Toda comunicación inter-módulo ocurre vía eventos de integración en `BuildingBlocks.Contracts` + RabbitMQ con **Outbox / Inbox** y proyección local en el módulo consumidor.
2. **Aislamiento estricto de capas:**
   - `*.Domain` no tiene dependencias externas (ni NuGet de infraestructura ni EF Core).
   - `*.Application` no referencia EF Core ni detalles de persistencia; organiza casos de uso como *Vertical Slices* en `Features/<CasoDeUso>/`.
   - `NetArchTest` (`Category=Architecture`) valida estas fronteras automáticamente.
3. **Mediador custom, idempotencia y contratos MCP uniformes en escrituras:**
   - Toda operación de escritura pasa por el Mediador custom (`Tracing` → `Validation` → `Idempotency` → `UnitOfWork`) y exige `idempotencyKey` UUID.
   - Respuesta de éxito obligatoria en **3 partes**:
     1. Confirmación explícita + *diff* de lo ejecutado.
     2. Desglose específico del dominio.
     3. Advertencias parciales no bloqueantes + nuevo estado resumido.
   - Errores de negocio autocorregibles con `isError: true`: `[ERROR_CODE]`, motivo, contexto actual y siguiente paso sugerido.
   - Presupuesto de tools: **< 15 tools** expuestas inicialmente por sesión en `/mcp` (`4` de Core + `open_module_context` si existen módulos activos latentes) o en cada ruta segmentada `/mcp/{modulo}`, mediante visibilidad por módulos activos y divulgación progresiva (`ADR-0005`).
4. **Identidad determinista vía JWT Bearer:**
   - El actor (`UserId`) siempre se obtiene desde `ICurrentUser` (claim `sub` del JWT validado). **Nunca** expongas `userId` ni la identidad del actor como parámetro de entrada para el LLM.
5. **Integración con contenedores reales:**
   - Los tests de integración (`Category=Integration`) usan **siempre `Testcontainers`** (PostgreSQL + RabbitMQ reales con `WebApplicationFactory`). **Prohibido** usar `EF InMemoryDatabase` o mocks de bus para validar persistencia/Outbox/Inbox.
6. **Higiene de código y configuración:**
   - `Directory.Build.props` impone `Nullable=enable`, analyzers estrictos y `TreatWarningsAsErrors=true`. No deshabilites warnings ni suprimas reglas sin justificación explícita.
   - Gestiona versiones NuGet exclusivamente en `Directory.Packages.props` (*Central Package Management*).
   - En `Finance`, aritmética exacta (`decimal`/céntimos) con reparto determinista de residuo (*largest remainder*) y libro mayor *append-only* (anular = `VOIDED`, nunca `DELETE`/`UPDATE` destructivo).
