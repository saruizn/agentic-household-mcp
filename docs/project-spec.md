# Agentic Household MCP — Especificación y Arquitectura Viva

> Documento vivo donde se recogen todas las decisiones funcionales y técnicas acordadas antes de iniciar la implementación.

---

## 1. Visión y Filosofía

- **Propósito:** Servidor MCP (*Model Context Protocol*) en .NET para la gestión compartida de convivencia, gastos y compras en grupos de $N$ personas (parejas, pisos compartidos, viajes o grupos mayores).
- **Filosofía de uso (*Agent-First*):**
  - El sistema se modela en torno a intenciones conversacionales (`Humano → Agente → Sistema`), sin pantallas ni CRUDs tradicionales.
  - El LLM interpreta el lenguaje natural, resuelve ambigüedades y negocia con el usuario.
  - El servidor .NET garantiza validación determinista, cálculo aritmético exacto, transacciones atómicas e idempotencia.
- **Filosofía de desarrollo (*AI-First*):**
  - Código, estructura de proyectos, telemetría y tests diseñados para que agentes de IA puedan desarrollar, probar y depurar de forma autónoma sin degradar la arquitectura.
- **Alcance MVP2:** **Core** + **Contabilidad (Finanzas)** + **Compras y Despensa**, validando desde el inicio la comunicación real entre módulos mediante eventos de dominio/integración.

---

## 2. Decisiones Transversales de Diseño MCP

- **Fachada única (`/mcp`):** Un único endpoint MCP público que mantiene el catálogo compacto (**< 15 tools** en total) para no degradar el contexto del LLM.
- **Separación Resources vs. Tools:**
  - **Resources:** Lectura pasiva de contexto (identidad, espacios activos, miembros, saldos, lista de compra, inventario) para resolver IDs, alias y reglas sin gastar turnos ni mutar estado.
  - **Tools:** Operaciones de escritura y orquestación agrupadas por cohesión funcional, con soporte para lotes (*batch*) e idempotencia explícita (`idempotencyKey` UUID).
- **Contrato de respuesta uniforme de las Tools:**
  1. Confirmación explícita + *diff* de lo ejecutado.
  2. Desglose específico del dominio.
  3. Advertencias parciales no bloqueantes + nuevo estado resumido.
- **Contrato de errores autocorregibles:**
  - Errores de negocio con `isError: true` y formato uniforme: `[ERROR_CODE]`, motivo, contexto actual y siguiente paso sugerido.
- **Identidad y autoría determinista:**
  - El servidor identifica al actor (`User`) a partir del token de autenticación en cada petición; nunca se pide al LLM que pase su propio `userId` como parámetro.

---

## 3. Arquitectura Técnica y Stack .NET

### 3.1 Stack Tecnológico Cerrado
- **Plataforma:** .NET + ASP.NET Core
- **SDK MCP:** SDK oficial de MCP para .NET (`ModelContextProtocol.AspNetCore`)
- **Orquestación y Telemetría:** .NET Aspire (`AppHost` + `ServiceDefaults` + **OpenTelemetry** para trazas distribuidas, logs estructurados y métricas) + `Microsoft.Extensions.Http.Resilience` + Health Checks
- **Gateway / Reverse Proxy:** **YARP** + Fachada `/mcp`
- **Persistencia:** EF Core (**Code-First** con migraciones automáticas) + **PostgreSQL** (un DbContext/BD independiente por módulo)
- **Mensajería entre módulos:** **RabbitMQ** + patrón **Outbox / Inbox** (consumo idempotente)
- **Aplicación y Mediación:** **Mediador custom** con *pipeline behaviors* (`ValidationBehavior`, `TracingBehavior`, `IdempotencyBehavior`, `UnitOfWorkBehavior`) + **FluentValidation**
- **Autenticación:** **JWT Bearer**

### 3.2 Topología, Enrutamiento y Responsabilidades
- **Hosts separados por módulo** detrás de un único **Gateway Host**:
  1. **Gateway Host (`YARP + Fachada /mcp`) — *Solo borde y enrutamiento*:**
     - Valida el JWT Bearer, extrae el `UserId` (`sub`) de forma determinista, aplica CORS/rate limiting y propaga `traceparent` (OTel).
     - Enruta peticiones HTTP tradicionales vía **YARP** (`/api/core/*`, `/api/finance/*`, etc.).
     - Expone `/mcp` como fachada federada dinámica (`ADR-0005`) con **3 capas**:
       1. *Visibilidad por usuario:* filtra `tools/list` y `resources/list` según los módulos activos del usuario autenticado (consultando su contexto en Core).
       2. *Divulgación progresiva por sesión (`McpFederation:DiscoveryMode = Progressive | ActiveModulesOnly`):* cada sesión nueva en `/mcp` arranca ligera con las 4 tools de `Core` (+ `open_module_context` solo si tiene módulos activos latentes) y desbloquea las tools de un módulo al leer cualquiera de sus Resources o invocar `open_module_context`, emitiendo `notifications/tools/list_changed` (y `notifications/resources/list_changed` ante cambios de contexto/módulos).
       3. *Rutas segmentadas para subagentes (`/mcp/{modulo}`, p. ej. `/mcp/core`, `/mcp/finance`):* exponen directamente las tools del módulo destino sin divulgación progresiva junto a los Resources `core://` en modo solo lectura (sin tools de escritura de `Core`), devolviendo `[TOOL_NOT_AVAILABLE_IN_ROUTE]` si se invoca una tool ajena.
     - Enruta `tools/call` (por registro dinámico de tool + `open_module_context`) y `resources/read` (por esquema URI: `core://`, `finance://`, `pantry://`) al host dueño. No contiene lógica de negocio ni acceso a bases de datos.
  2. **Core Host:**
     - Dueño de espacios, miembros, roles, invitaciones, catálogo de módulos (`ModuleCatalog` / `availableModules`) y contexto compartido.
     - BD propia en PostgreSQL + `Outbox`. Publica eventos en RabbitMQ (`WorkspaceCreated`, `MemberAdded`, `MemberLinked`, `MemberArchived`, `ModuleToggled`, etc.).
  3. **Finanzas Host (Contabilidad):**
     - Dueño de gastos, repartos, deudas, liquidaciones y anulaciones auditadas.
     - BD propia en PostgreSQL + `Outbox`/`Inbox`.
     - Mantiene una **proyección local ligera** (réplica de espacios, miembros y módulos activos) actualizada mediante eventos de Core para validar reglas sin acoplamiento síncrono HTTP.
  4. **Futuros Hosts (ej. Compras y Despensa):**
     - Mismo patrón aislado: se añaden conectándose a RabbitMQ y registrando sus rutas/prefijos en el Gateway.
- **Piezas transversales:**
  - `BuildingBlocks` (sin lógica de negocio): Mediador custom y behaviors, `Result` / errores `[ERROR_CODE]`, abstracciones de Outbox/Inbox y EventBus, contratos de eventos de integración.
  - `AppHost` + `ServiceDefaults`: Orquestación Aspire de PostgreSQL, RabbitMQ, Gateway y hosts de dominio.

### 3.3 Capas Internas por Módulo y Organización del Repo (*AI-First*)
- **Límites duros por proyecto (`.csproj` separados):** Cada módulo y cada capa es un `.csproj` independiente (sin referencias cruzadas entre `Core.*` y `Finance.*`), organizados bajo una solución raíz.
- **Capas de cada módulo:**
  - `*.Domain`: Entidades, *Value Objects*, invariantes puras y eventos de dominio. Cero dependencias externas.
  - `*.Application`: *Vertical Slices* en `Features/<CasoDeUso>/` (`Command`/`Query`, `Validator`, `Handler`, `Response`) + integración con el Mediador custom.
  - `*.Infrastructure`: `DbContext` EF Core, migraciones, `Outbox`/`Inbox`, RabbitMQ, telemetría.
  - `*.Host`: Endpoints internos ASP.NET + definición de Tools/Resources MCP.
- **Guardrails del repositorio:**
  - `AGENTS.md` en raíz con mapa del repo, comandos y reglas inviolables.
  - `Directory.Build.props` (`Nullable=enable`, analyzers estrictos, `TreatWarningsAsErrors=true`).
  - `Directory.Packages.props` (*Central Package Management*).
  - `docs/` con ADRs y especificaciones funcionales cerradas por módulo.

### 3.4 Estrategia de Testing (xUnit + Shouldly/AwesomeAssertions)
Etiquetado con `[Trait("Category", "Unit" | "Integration" | "E2E")]`:
1. **Unit Tests (`Domain` + `Application`):** Invariantes puras, aritmética/redondeos, máquinas de estado, validators y behaviors del mediador (feedback en milisegundos).
2. **Architecture Tests (`NetArchTest`):** Verifican que `Domain` no tenga dependencias externas, `Application` no toque EF Core y no existan referencias cruzadas entre módulos.
3. **Integration Tests por Host (`Testcontainers`):** PostgreSQL real + RabbitMQ real en contenedores (`WebApplicationFactory`). Prueban migraciones, transacción + Outbox → RabbitMQ → Inbox idempotente e `idempotencyKey`.
4. **End-to-End MCP Tests (`Aspire.Hosting.Testing` + `McpClient`):** Pruebas reales contra `Gateway /mcp` con JWT Bearer verificando `tools/list`, `resources/list`, flujo conversacional de tools/resources y contratos de respuesta/error.

### 3.5 Despliegue Automático y Entornos Efímeros (CI/CD)
- **EF Core Code-First + Migraciones automáticas:** Cada módulo versiona sus migraciones y un *migration runner* las aplica automáticamente al arrancar en local/entornos efímeros junto con un *seed* de demo (espacio de ejemplo + JWTs de prueba).
- **Entornos efímeros por PR (feature o bug):**
  - Al abrir/actualizar una PR (por un humano o un agente de IA), **GitHub Actions** ejecuta el pipeline completo de tests y despliega un entorno aislado (compatible con *free tiers* usando PostgreSQL, ej. Oracle Cloud Always Free + Traefik/Coolify o Azure Container Apps + Neon + CloudAMQP), comentando la URL en la PR.
  - Al cerrar o mergear la PR, otro workflow destruye automáticamente el entorno efímero.
- **Página de Preview / Playground Web para validación humana:**
  - Cada entorno efímero publica una web ligera donde un humano puede probar la feature programada por la IA: selector rápido de usuario (`User A` / `User B` con JWT de demo), consola/chat conectado a `/mcp`, inspector vivo de `Resources` y enlace directo al dashboard de OpenTelemetry (Aspire).

---

## 4. Módulo 0: Core (Definición Funcional Cerrada)

### 4.1 Fronteras del Módulo
- **Responsabilidad:** Gestionar espacios de convivencia (`Workspace`), identidad de acceso (`User`), membresía de $N$ participantes (`Member`), gobernanza de roles, activación/desactivación de módulos por espacio y contexto operativo compartido.
- **Fuera de alcance:**
  - Reglas financieras, moneda de gasto o pesos de reparto (pertenece a Contabilidad).
  - Preferencias privadas de conversación, tono o memoria personal de cada usuario (pertenece al Agente cliente).

### 4.2 Modelo de Identidad y Participación (`User` vs. `Member`)
- **`User`:** Cuenta autenticada que habla con un agente (identificada vía JWT).
- **`Member`:** Participante operativo dentro de un `Workspace`, con tres estados:
  - `LINKED`: Vinculado a un `User` real; puede operar desde su propio agente.
  - `MANAGED`: Participante gestionado sin cuenta propia (`userId = null`); permite registrar gastos/compras en su nombre desde el primer día.
  - `ARCHIVED`: Miembro dado de baja con historial previo; se conserva intacto para integridad histórica pero no entra en operaciones futuras.
- **Modos soportados:** Gestor único (1 `User` gestiona $N$ `Members`), colaborativo total ($N$ `Users` vinculados) e híbrido.
- **Contexto compartido:** Lista ligera de notas en texto libre a nivel de espacio o de miembro (restricciones dietéticas, reglas del hogar, etc.) compartida entre todos los agentes del grupo.

### 4.3 Casos de Uso del Core
- **CU-CORE-01 — Crear un espacio (`Workspace`):** Crea grupo aislado con nombre, zona horaria y módulos activos iniciales; asigna al creador como primer `Member` con rol `ADMIN` en estado `LINKED`.
- **CU-CORE-02 — Incorporar o actualizar miembros de forma idempotente:** Alta en estado `MANAGED` con alias único normalizado; si el alias ya existe, actualiza y devuelve el existente sin duplicar ni fallar. Publica `MemberAdded`.
- **CU-CORE-03 — Generar invitación y vincular cuenta (*Claim Member*):** Un `ADMIN` genera código temporal para un `Member` `MANAGED`; al canjearlo un `User`, pasa a `LINKED` heredando todo su historial previo en todos los módulos.
- **CU-CORE-04 — Configurar módulos y contexto operativo compartido:** Encender/apagar módulos (conservando datos históricos al desactivar) y añadir/eliminar notas de convivencia a nivel de espacio o miembro.
- **CU-CORE-05 — Consultar contexto activo del usuario:** Devuelve espacios activos del `User`, módulos habilitados, notas y lista de miembros con estados y alias para distinguir `ActorMemberId` de `Target/PayerMemberId` o pedir aclaración si hay múltiples espacios.
- **CU-CORE-06 — Archivar o dar de baja a un miembro:** Elimina si no tiene historial en ningún módulo; si tiene historial, pasa a `ARCHIVED`, publica `MemberArchived` y adjunta advertencias cruzadas (ej. saldos pendientes). Impide dejar un espacio sin ningún `ADMIN` activo.
- **CU-CORE-07 — Gobernanza de roles y desvinculación:** Promover/degradar roles (`ADMIN ↔ MEMBER`) y desvincular `User` de `Member` (`LINKED → MANAGED`) manteniendo al participante operativo.

### 4.4 Primitivas MCP del Core (2 Resources + 4 Tools)
- **Resources:**
  - `core://context/me`: Mapa global del usuario autenticado (espacios activos, módulos habilitados, catálogo `availableModules` de módulos activables, `myMemberId` / `myAlias`).
  - `core://workspaces/{workspaceId}`: Detalle completo del espacio (configuración, módulos activos, catálogo `availableModules`, notas del espacio y lista de miembros con alias, rol, estado y notas personales).
- **Tools:**
  - `create_workspace`: Crea espacio, asigna al creador como `ADMIN` y permite alta inicial de miembros en lote.
  - `upsert_workspace_members`: Gestión en lote (`ADD_OR_UPDATE`, `ARCHIVE`, `CHANGE_ROLE`, `UNLINK_USER`).
  - `manage_member_link`: `GENERATE_INVITE` y `CLAIM_INVITE` (`MANAGED → LINKED`).
  - `update_workspace_context`: Activa/desactiva módulos y gestiona notas de contexto compartido (espacio o miembro).

---

## 5. Módulo 1: Contabilidad / Finanzas (Definición Funcional Cerrada)

### 5.1 Fronteras e Invariantes del Dominio
- **Responsabilidad:** Configuración financiera del espacio, registro de gastos (simples, multipagador y tickets mixtos por líneas), pesos/reglas de reparto, gastos recurrentes, libro mayor inmutable con anulaciones auditadas, cálculo de balances netos, simplificación de deudas y liquidaciones (*settlements*).
- **Fuera de alcance:** Catálogo de productos/stock de despensa y ejecución bancaria real (el sistema registra la liquidación declarada, no mueve dinero real).
- **Invariantes clave:**
  - **Moneda única por espacio:** Todo el libro mayor y balances operan en la moneda base del `Workspace` (ej. `EUR`).
  - **Aritmética exacta y redondeo determinista:** Importes exactos (`decimal` / céntimos) con asignación reproducible del residuo (*largest remainder*) para garantizar siempre `sum(splits) == totalAmount`.
  - **Modelo unificado de Gasto (`Expense`):** Soporta **1..N pagadores** (`Payers`, que pueden ser miembros o `SHARED_POOL`) y **1..N líneas** (`Lines`, para gastos simples o tickets mixtos), cumpliendo siempre `sum(Payers) == sum(Lines) == TotalAmount`.
  - **Cuenta Común / Fondo Compartido (`SHARED_POOL` opcional):** Permite aportar dinero al fondo común (`Member → SHARED_POOL`) y pagar gastos desde él (`Payer = SHARED_POOL`) sin generar deudas personales entre miembros (ideal para aportes variables por porcentaje de sueldo). También soporta gastos personales pagados con tarjeta común (deuda hacia el fondo) y reembolsos (`SHARED_POOL → Member`).
  - **Libro mayor inmutable (*Append-Only*):** Ningún gasto ni liquidación se borra ni se edita destructivamente; corregir implica anular (`VOIDED` con motivo, actor y timestamp) y, si aplica, registrar el reemplazo.
  - **Miembros `ARCHIVED`:** No entran en nuevos gastos ni reglas recurrentes, pero **sí** pueden liquidar su saldo pendiente (`!= 0`).

### 5.2 Casos de Uso de Contabilidad (7 Casos con Intención Conversacional)

- **CU-FIN-01 — Configurar reglas financieras del espacio**
  - *Petición al agente:* `"Pon el piso en euros y configura el reparto por defecto para que yo pague el 60% y Luis el 40% porque tengo la habitación grande."`
  - *Reglas:* Define `currency` (ISO-4217) y `defaultSplitRule` (`EQUAL` o `WEIGHTS`). Si ya existen movimientos en el libro mayor, impide cambiar de moneda (`[CURRENCY_CHANGE_FORBIDDEN]`). Los miembros nuevos vía `MemberAdded` entran automáticamente si la regla es `EQUAL`, o con peso `0` + advertencia en `summary` si es `WEIGHTS`.

- **CU-FIN-02 — Registrar gasto (simple, multipagador, cuenta común o ticket mixto)**
  - *Petición al agente:* `"He pagado 95€ en el súper: 60€ son de comida común, 20€ son solo para Ana y 15€ para repartir entre Ana y Carlos."` / `"Hemos pagado 85€ del súper con la cuenta común."` / `"Pagamos la cena de 80€ entre Luis (50€) y yo (30€), a repartir entre los cuatro por igual."`
  - *Reglas:* Requiere `idempotencyKey` UUID. Valida `amount > 0`, `sum(payers) == sum(lines) == totalAmount` (`[EXPENSE_AMOUNT_MISMATCH]`) y que ningún participante esté `ARCHIVED` (`[ARCHIVED_MEMBER_NOT_ALLOWED]`). Cada pagador puede ser un `MemberId` o `SHARED_POOL` (si es `SHARED_POOL` para gasto común, resta del saldo del fondo sin generar deuda entre miembros). Cada línea admite `DEFAULT`, `EQUAL`, `WEIGHTS` o `EXACT`. Publica `ExpenseRecorded`.

- **CU-FIN-03 — Anular o corregir un movimiento de forma auditada**
  - *Petición al agente:* `"Me equivoqué al apuntar la factura de la luz de ayer: no eran 65€, eran 56€, corrígelo."` / `"Anula el gasto del taxi de anoche porque al final lo pagó la empresa."`
  - *Reglas:* Nunca borra ni sobrescribe el registro original. Marca el movimiento como `VOIDED` con `reason` obligatorio (`[ENTRY_ALREADY_VOIDED]` si ya lo estaba). Si hay corrección (`replacement`), anula el original y crea el nuevo en la misma transacción EF Core enlazando `replacedByEntryId`. Publica `EntryVoided`.

- **CU-FIN-04 — Gestionar gastos recurrentes**
  - *Petición al agente:* `"Apunta un gasto recurrente de 900€ de alquiler el día 1 de cada mes que pago yo y se reparte a partes iguales."` / `"Pausa el gasto recurrente del gimnasio."`
  - *Reglas:* Soporta acciones `CREATE`, `UPDATE`, `PAUSE`, `RESUME`, `DELETE_RULE` y `RUN_DUE`. Pausar o eliminar una regla nunca afecta a gastos ya emitidos. Al vencer (`RUN_DUE`), materializa un `Expense` normal con `idempotencyKey = recurring:{ruleId}:{occurrenceDate}`. Si un participante pasa a `ARCHIVED`, la regla se auto-pausa con advertencia en `summary`.

- **CU-FIN-05 — Consultar balances, cuenta común, deudas simplificadas e historial**
  - *Petición al agente:* `"¿Cómo van las cuentas del viaje? ¿Quién le debe a quién y cuánto?"` / `"¿Cuánto dinero queda en la cuenta común y cuánto ha metido cada uno este mes?"`
  - *Reglas:* Resuelto mediante Resources (`summary` y `ledger`) sin gastar Tool. Calcula balance neto por miembro (`pagado + liquidaciones enviadas - consumido - liquidaciones recibidas`, excluyendo `VOIDED`), el saldo e historial de aportaciones de `SHARED_POOL`, garantizando invariante de suma cero en balances personales, y calcula el plan mínimo de transferencias sugerido (*min-cash-flow*). Incluye miembros `ARCHIVED` si tienen saldo `!= 0`.

- **CU-FIN-06 — Registrar liquidación o movimiento de cuenta común (*Settlement / Pool Transfer*)**
  - *Petición al agente:* `"Luis me acaba de hacer un Bizum de 45€ para saldar lo suyo."` / `"Este mes he cobrado 2.000€, así que he metido 1.000€ en la cuenta común."` / `"Me he reembolsado 60€ de la cuenta común por el súper que pagué con mi tarjeta."`
  - *Reglas:* Modela transferencias dirigidas `From → To` donde ambos extremos pueden ser `MemberId` o `SHARED_POOL` (`Member → Member` es liquidación; `Member → SHARED_POOL` es aportación al fondo sin generar deuda; `SHARED_POOL → Member` es reembolso). Valida `From != To` (`[SELF_SETTLEMENT_NOT_ALLOWED]`) y `amount > 0`. Permite liquidar cuentas de miembros `ARCHIVED`. Si una liquidación supera la deuda neta sugerida, no bloquea, pero añade advertencia indicando el nuevo saldo invertido. Publica `SettlementRecorded`.

- **CU-FIN-07 — Reacción a eventos externos (`Inbox` idempotente)**
  - *Petición / disparador al agente:* El usuario interactúa con otro módulo (`"Ya he terminado la compra del súper, ha costado 48,20€"` en Compras, o `"Da de baja a Carlos del piso"` en Core) y Contabilidad reacciona automáticamente sin intervención manual.
  - *Reglas:* Consume eventos de RabbitMQ con `Inbox` por `eventId`: `WorkspaceCreated`/`ModuleToggled` (gestiona proyección local; si `FINANCE` está apagado devuelve `[MODULE_DISABLED]`), `MemberAdded`/`MemberLinked`, `MemberArchived` (auto-pausa recurrentes y alerta si hay saldo `!= 0`) y `ShoppingTripCompleted` (crea `Expense` idempotente con `shopping:{tripId}`).

### 5.3 Primitivas MCP de Contabilidad (2 Resources + 5 Tools)
*(Acumulado del servidor: 4 Core + 5 Contabilidad = **9 tools** de un presupuesto máximo de `< 15`)*

- **Resources:**
  - `finance://workspaces/{workspaceId}/summary`: Moneda base, regla de reparto por defecto, `sharedPoolBalance` y resumen de aportaciones, balances netos por miembro, plan mínimo de pagos sugerido y alertas (ej. `ARCHIVED` con saldo pendiente o reglas auto-pausadas).
  - `finance://workspaces/{workspaceId}/ledger`: Movimientos recientes del libro mayor (gastos, aportaciones/reembolsos, anulaciones, liquidaciones) y reglas recurrentes activas/pausadas.
- **Tools:**
  - `configure_finance_workspace`: Configura moneda base y pesos/regla de reparto por defecto del espacio.
  - `record_expense`: Registra gastos simples, multipagador, pagados desde `SHARED_POOL` o tickets mixtos por líneas (en lote/atómico, con `idempotencyKey`).
  - `void_or_correct_entry`: Anula de forma auditada un gasto o liquidación (`VOID`) y opcionalmente registra el sustituto corregido en la misma transacción.
  - `record_settlement`: Registra en lote liquidaciones (`Member → Member`), aportaciones a cuenta común (`Member → SHARED_POOL`) o reembolsos (`SHARED_POOL → Member`).
  - `manage_recurring_expenses`: Crea, actualiza, pausa, reanuda, elimina o dispara manualmente vencimientos de reglas recurrentes.

---

## 6. Hoja de Ruta / Fases de Implementación

- **Fase 1 (MVP1 — En ejecución):**
  1. **Oleada 1 (Cimientos y Transversales):** Scaffolding de solución `.NET 10` (`net10.0`), `Directory.Build.props`, `Directory.Packages.props`, `AGENTS.md`, `docs/architecture/adr/`, `ServiceDefaults`, `BuildingBlocks` (Mediador custom + Behaviors, `Result`/`[ERROR_CODE]`, Outbox/Inbox, RabbitMQ EventBus, contratos de eventos e identidad JWT) y `Architecture.Tests`.
  2. **Oleada 2 (Módulos de Dominio en paralelo):**
     - **Módulo Core** (`Core.Domain`, `Core.Application`, `Core.Infrastructure` + migraciones Code-First, `Core.Host` con sus 2 Resources y 4 Tools, `Core.UnitTests` y `Core.IntegrationTests` con Testcontainers).
     - **Módulo Finanzas / Contabilidad** (`Finance.Domain`, `Finance.Application`, `Finance.Infrastructure` + migraciones Code-First + `Inbox`/`Outbox`, `Finance.Host` con sus 2 Resources y 5 Tools, `Finance.UnitTests` y `Finance.IntegrationTests` con Testcontainers).
  3. **Oleada 3 (Gateway, Orquestación Aspire, Playground y E2E):**
     - **Gateway Host** (`YARP + Fachada /mcp` agregando Core + Finanzas + JWT Bearer + página ligera de Preview/Playground Web) y **`AppHost` (.NET Aspire)** con PostgreSQL + RabbitMQ + migrations/seed runner.
     - **End-to-End MCP Tests** (`EndToEnd.Mcp.Tests`) y **CI/CD en GitHub Actions** (tests + despliegue de entornos efímeros por PR).
- **Fase 2 (Siguiente corte):**
  - Análisis funcional e implementación del **Módulo 2: Compras y Despensa** (`Pantry.*` + evento `ShoppingTripCompleted` → Contabilidad).
