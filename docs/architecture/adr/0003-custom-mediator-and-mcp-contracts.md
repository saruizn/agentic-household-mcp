# ADR-0003: Mediador Custom, Contratos MCP Uniformes e Identidad JWT

- **Estado:** Aceptada
- **Fecha:** 2026-12-07

## Contexto

En un sistema *Agent-First*, las *Tools* MCP son invocadas por un LLM sujeto a reintentos, ambigüedades de lenguaje natural y errores de parámetros. Si cada caso de uso implementa su propia validación, manejo de transacciones, idempotencia, formato de salida y resolución de usuario, las respuestas se vuelven inconsistentes para el modelo y frágiles ante fallos de red o reintentos del agente. Asimismo, delegar la identidad del usuario actor a un parámetro del LLM introduce riesgos graves de seguridad y suplantación.

## Decisión

Estandarizar toda la capa de aplicación y exposición MCP sobre tres pilares transversales:

1. **Mediador custom con *Pipeline Behaviors* en `BuildingBlocks`:**
   - Implementación propia, ligera y sin dependencias comerciales/externas en `BuildingBlocks` para despachar `ICommand` / `IQuery` hacia *Vertical Slices* (`Features/<CasoDeUso>/`).
   - Orden fijo de *behaviors* transversales:
     1. `TracingBehavior`: Instrumentación OpenTelemetry por caso de uso.
     2. `ValidationBehavior`: Ejecución determinista de reglas `FluentValidation`.
     3. `IdempotencyBehavior`: Obligatorio en escrituras mediante `idempotencyKey` (UUID), devolviendo el resultado previo si la clave ya fue procesada.
     4. `UnitOfWorkBehavior`: Transacción atómica en base de datos + persistencia de mensajes `Outbox`.
2. **Contrato uniforme de respuesta en *Tools* MCP (3 partes):**
   Toda *Tool* exitosa responde con estructura fija optimizada para consumo por LLM:
   1. **Confirmación explícita + *diff*** de lo ejecutado.
   2. **Desglose específico** del dominio (repartos, líneas, participantes).
   3. **Advertencias parciales no bloqueantes + nuevo estado resumido** (ej. saldos actualizados o reglas auto-pausadas).
3. **Contrato uniforme de errores autocorregibles:**
   - Los errores de negocio devuelven `isError: true` mediante el tipo `Result` con formato estándar: `[ERROR_CODE]`, motivo claro, contexto actual y siguiente paso sugerido (ej. `[CURRENCY_CHANGE_FORBIDDEN]`, `[EXPENSE_AMOUNT_MISMATCH]`, `[MODULE_DISABLED]`), permitiendo al agente corregir su llamada o consultar un *Resource* sin intervención humana.
4. **Identidad determinista vía JWT Bearer (`ICurrentUser`):**
   - El Gateway valida el token JWT Bearer y los hosts resuelven al actor (`UserId`) exclusivamente a través de `ICurrentUser` (claim `sub`). Nunca se expone `actorUserId` ni la identidad propia como parámetro de entrada de las *Tools* MCP.

## Consecuencias

### Positivas
- Código de casos de uso limpio y predecible para humanos y agentes de IA: cada *Handler* se centra únicamente en reglas de dominio.
- Seguridad e idempotencia garantizadas por construcción en todas las mutaciones.
- Tasa de recuperación autónoma muy alta del LLM ante errores de validación o estado.

### Negativas / Mitigaciones
- **Mantenimiento interno del Mediador:** Al no usar librerías de terceros (como MediatR), el equipo mantiene el despachador. Se mantiene intencionalmente minimalista (~100 líneas en `BuildingBlocks`) y cubierto por *Unit Tests*.
- **Disciplina en el formato de salida y códigos de error:** Se verifica mediante contratos compartidos en `BuildingBlocks` y tests E2E sobre `/mcp`.

## Alternativas Consideradas

- **MediatR de terceros:** Descartado para evitar dependencias externas innecesarias, cambios de licencia y acoplamiento en capas `Application`, dado que el patrón *pipeline* requerido es acotado y estable.
- **Pasar `userId` como argumento en los schemas MCP:** Descartado por vulnerabilidad de suplantación e inducción a alucinaciones de UUID por parte del LLM.
- **Excepciones no estructuradas o respuestas ad-hoc por tool:** Descartado porque impide al agente distinguir errores recuperables de fallos técnicos y degrada la consistencia conversacional.
