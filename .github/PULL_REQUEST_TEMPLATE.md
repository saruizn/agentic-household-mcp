## Resumen del cambio

- **Issue relacionada:** Closes #
- **Módulo(s) afectado(s):** `Core` / `Finance` / `Gateway` / `BuildingBlocks` / `Infra`
- **Intención conversacional / problema resuelto:**

## Verificación de Guardrails AI-First

- [ ] `dotnet build` compila con **0 warnings y 0 errores** (`TreatWarningsAsErrors=true`).
- [ ] Cero referencias cruzadas entre módulos (`Core.*` y `Finance.*`) y capas respetadas (`NetArchTest` en verde).
- [ ] Presupuesto del servidor MCP respetado (**< 15 tools** en `/mcp`) y respuestas con contrato de 3 partes / `[ERROR_CODE]`.
- [ ] Identidad del actor obtenida únicamente desde `ICurrentUser` (JWT `sub`), nunca como parámetro del LLM.
- [ ] Si hay cambios de modelo EF Core, incluye migración **Code-First** verificada contra PostgreSQL real.
- [ ] Documentación viva actualizada (`docs/project-spec.md` / ADRs) si cambia algún contrato o decisión arquitectónica.

## Cobertura de Tests (Happy Path + Caminos Negativos)

- [ ] `Category=Unit` en verde
- [ ] `Category=Architecture` en verde
- [ ] `Category=Integration` (PostgreSQL + RabbitMQ Testcontainers) en verde
- [ ] `Category=E2E` (`Gateway /mcp` con `McpClient`) en verde
- [ ] Si es bugfix: incluye test de regresión que reproducía el fallo antes del fix

## Validación Humana (Entorno Efímero / Playground)

- [ ] Escenario probado manualmente en el Playground Web del entorno efímero de la PR
