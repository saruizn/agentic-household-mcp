# ADR-0004: PostgreSQL Code-First, Migraciones Automáticas y Entornos Efímeros por PR

- **Estado:** Aceptada
- **Fecha:** 2026-12-07

## Contexto

El desarrollo *AI-First* requiere ciclos de verificación rápidos y reproducibles: los tests deben validar transacciones reales, restricciones relacionales y patrones `Outbox`/`Inbox` sin falsear el comportamiento con bases de datos en memoria. Al mismo tiempo, cada Pull Request generada por un humano o por un agente de IA necesita poder validarse de extremo a extremo en un entorno aislado desplegable con coste mínimo o nulo (*free tiers*), ofreciendo a un revisor humano una forma inmediata de probar la funcionalidad sin levantar el entorno en su máquina local.

## Decisión

1. **PostgreSQL con EF Core Code-First aislado por módulo:**
   - Todos los módulos persisten su estado en **PostgreSQL** usando **EF Core Code-First**, con un `DbContext` y esquema/base de datos independiente por módulo (`Core` y `Finance`).
   - Las pruebas de integración usan **exclusivamente `Testcontainers`** (PostgreSQL + RabbitMQ reales), prohibiéndose explícitamente `EF InMemoryDatabase`.
2. **Migraciones automáticas y *Seed* de demostración:**
   - Cada módulo versiona sus migraciones en `*.Infrastructure`. Un *migration runner* orquestado al arranque aplica automáticamente las migraciones pendientes en local y en entornos efímeros, e inserta datos de ejemplo (*seed*: espacio demo y JWTs de prueba para `User A` y `User B`).
3. **Entornos efímeros por Pull Request (CI/CD en GitHub Actions):**
   - Al abrir o actualizar una PR, GitHub Actions ejecuta toda la pirámide de tests (`Unit`, `Architecture`, `Integration`, `E2E`) y despliega un entorno efímero aislado compatible con *free tiers* usando PostgreSQL (por ejemplo, Oracle Cloud Always Free + Traefik/Coolify o Azure Container Apps + Neon + CloudAMQP), publicando la URL de acceso como comentario en la PR.
   - Al cerrar o mergear la PR, otro workflow destruye automáticamente todos los recursos del entorno efímero.
4. **Preview / Playground Web integrado para validación humana:**
   - Cada entorno efímero (y el arranque local en Aspire) expone una página ligera de **Playground Web** servida desde el Gateway que incluye:
     - Selector rápido de usuario demo (`User A` / `User B` con JWT precargados).
     - Consola/chat interactivo conectado directamente al endpoint `/mcp`.
     - Inspector vivo de *Resources* (`core://...`, `finance://...`).
     - Enlace directo al dashboard de OpenTelemetry (Aspire) para inspeccionar trazas y eventos RabbitMQ.

## Consecuencias

### Positivas
- Paridad total entre desarrollo local (Aspire), tests de integración (`Testcontainers`) y entornos efímeros de PR sobre PostgreSQL real.
- Cero fricción para revisar PRs generadas por agentes de IA: el revisor abre la URL comentada en la PR y prueba la intención conversacional en el Playground Web.
- Coste operativo acotado mediante destrucción automática al cierre de la PR y compatibilidad con *free tiers*.

### Negativas / Mitigaciones
- **Riesgo de migraciones automáticas en producción futura:** El *migration runner* automático está pensado para desarrollo local y entornos efímeros; en un entorno productivo real deberá separarse en un paso explícito de *release* previo al tráfico.
- **Tiempo de arranque de contenedores en CI:** Se mitiga manteniendo la pirámide de tests segmentada por `[Trait("Category", ...)]` para iterar en milisegundos con `Unit` + `Architecture` antes de lanzar `Integration` y `E2E`.

## Alternativas Consideradas

- **`EF InMemoryDatabase` o SQLite para tests y previews:** Descartado porque no reproducen bloqueos transaccionales, concurrencia ni tipos/restricciones reales de PostgreSQL en el `Outbox`/`Inbox`.
- **Migraciones manuales en local/PR:** Descartado porque frena la autonomía de agentes de IA y rompe la creación desatendida de entornos efímeros.
- **Un único entorno de *staging* compartido:** Descartado porque las PRs concurrentes de múltiples agentes o ramas se sobrescribirían entre sí.
