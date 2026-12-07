# ADR-0002: Hosts Modulares, Proyección Local y Outbox/Inbox sobre RabbitMQ

- **Estado:** Aceptada
- **Fecha:** 2026-12-07

## Contexto

Un sistema *AI-First* desarrollado de forma autónoma por agentes de IA corre el riesgo de degenerar en un monolito acoplado ("big ball of mud") si los módulos comparten tablas, `DbContext` o referencias directas entre proyectos. Al mismo tiempo, módulos como **Finanzas** necesitan validar información gestionada por **Core** (espacios existentes, miembros activos o archivados, módulos habilitados) sin introducir acoplamiento temporal vía llamadas HTTP síncronas en cada operación.

## Decisión

Adoptar una arquitectura de **hosts modulares aislados** comunicados de forma asíncrona mediante eventos:

1. **Límites duros por `.csproj` y host independiente:**
   - Cada módulo (`Core`, `Finance`, futuro `Pantry`) se compone de proyectos `.csproj` separados por capa (`*.Domain`, `*.Application`, `*.Infrastructure`, `*.Host`) y corre en su propio proceso/host con su propia base de datos PostgreSQL.
   - Están prohibidas las referencias cruzadas entre módulos (`Core.*` ↔ `Finance.*`).
2. **Contratos de integración centralizados:**
   - Los eventos compartidos residen exclusivamente en `BuildingBlocks.Contracts` (ej. `WorkspaceCreated`, `MemberAdded`, `MemberLinked`, `MemberArchived`, `ModuleToggled`, `ShoppingTripCompleted`).
3. **Proyección local ligera en módulos consumidores:**
   - `Finance` mantiene una réplica local mínima (espacios, miembros, estado `LINKED`/`MANAGED`/`ARCHIVED` y módulos activos) actualizada por eventos de `Core`. De este modo valida reglas de negocio localmente en la misma transacción sin llamadas síncronas entre hosts.
4. **Consistencia fiable con Outbox / Inbox sobre RabbitMQ:**
   - El emisor persiste el evento de integración en su tabla `Outbox` dentro de la misma transacción EF Core que la mutación de dominio, garantizando entrega *at-least-once* hacia RabbitMQ.
   - El receptor registra el `eventId` en su tabla `Inbox` dentro de su transacción local para garantizar consumo idempotente ante reintentos o duplicados.
5. **Gobernanza automatizada con `NetArchTest`:**
   - La suite `Architecture.Tests` falla el build/CI si `*.Domain` adquiere dependencias externas, `*.Application` referencia EF Core o algún módulo referencia directamente a otro módulo.

## Consecuencias

### Positivas
- Aislamiento real: cada módulo puede evolucionar, migrarse y probarse sin efectos colaterales en otros módulos.
- Alta resiliencia: una caída temporal de `Core.Host` o de RabbitMQ no bloquea ni corrompe las operaciones ya confirmadas en `Finance.Host`.
- Guardrail objetivo para agentes de IA: `NetArchTest` bloquea desviaciones arquitectónicas en segundos.

### Negativas / Mitigaciones
- **Consistencia eventual entre módulos:** Entre la creación/archivado de un miembro en `Core` y su reflejo en `Finance` existe una latencia asíncrona mínima. Se mitiga propagando trazas OTel a través del bus y validando explícitamente el flujo `Outbox → RabbitMQ → Inbox` en tests de integración con `Testcontainers`.
- **Mayor complejidad inicial de infraestructura:** Mitigada centralizando las abstracciones de Outbox/Inbox y bus en `BuildingBlocks` y orquestando RabbitMQ automáticamente con `.NET Aspire`.

## Alternativas Consideradas

- **Monolito modular en un único proceso/BD compartida:** Descartado por facilitar acoplamientos accidentales a nivel de consultas SQL/joins entre módulos y dificultar el despliegue aislado futuro.
- **Comunicación síncrona HTTP/gRPC entre `Finance` y `Core`:** Descartada por acoplar disponibilidad, multiplicar latencia en cascada y complicar transacciones distribuidas.
