# ADR-0001: Gateway Único con YARP y Fachada MCP (`/mcp`)

- **Estado:** Aceptada
- **Fecha:** 2026-12-07

## Contexto

El sistema se organiza en hosts de dominio independientes (`Core.Host`, `Finance.Host` y futuros módulos como `Pantry.Host`). Exponer múltiples servidores MCP directamente al cliente LLM obligaría al usuario y al agente a configurar múltiples conexiones, duplicar autenticación y gestionar un catálogo disperso de herramientas. Además, un exceso de *tools* degrada el razonamiento del LLM y consume innecesariamente la ventana de contexto.

## Decisión

Implementar un único **Gateway Host** como punto de entrada público que combina **YARP** (para tráfico HTTP tradicional) y una **fachada única `/mcp`** (usando `ModelContextProtocol.AspNetCore`):

1. **Responsabilidad exclusiva de borde:** El Gateway valida el **JWT Bearer**, extrae de forma determinista el `UserId` (claim `sub`), aplica CORS y *rate limiting*, y propaga `traceparent` de OpenTelemetry hacia los hosts internos. No contiene lógica de negocio ni acceso a bases de datos.
2. **Enrutamiento dual:**
   - **HTTP (YARP):** Enruta `/api/core/*`, `/api/finance/*`, etc., hacia los hosts de dominio correspondientes.
   - **MCP (`/mcp`):** Actúa como agregador federado. Unifica `tools/list` y `resources/list` de todos los hosts registrados y despacha `tools/call` (por tabla de registro de *tool*) y `resources/read` (por esquema URI: `core://`, `finance://`, `pantry://`) al host dueño.
3. **Presupuesto estricto de herramientas (`< 15` tools):** El catálogo agregado en `/mcp` se mantiene por debajo de 15 *tools* globales (en MVP1: 4 de Core + 5 de Finanzas = **9 tools**), priorizando *Resources* para lectura pasiva y *Tools* cohesivas con soporte de lotes (*batch*).
4. **Ruta de evolución futura:** Si el crecimiento de futuros módulos (Compras, Despensa, Tareas) acerca el catálogo al límite de 15 *tools*, la fachada del Gateway evolucionará hacia:
   - **Filtrado dinámico** de `tools/list` por módulos activos del espacio o intención de sesión, o
   - **Endpoints segmentados** por dominio (`/mcp/{modulo}`) manteniendo `/mcp` como fachada principal.

## Consecuencias

### Positivas
- Experiencia unificada para clientes MCP: una sola URL (`/mcp`) y un único flujo de autenticación JWT.
- Mantiene el catálogo compacto y legible para el LLM, maximizando precisión en la selección de *tools*.
- Permite añadir, escalar o reemplazar hosts de dominio detrás del Gateway sin romper al cliente.

### Negativas / Mitigaciones
- **Salto de red adicional y riesgo de punto único de fallo en el borde:** Se mitiga manteniendo el Gateway completamente *stateless*, con `Microsoft.Extensions.Http.Resilience` y *health checks* en `.NET Aspire`.
- **Sincronización del catálogo federado:** Requiere registro explícito y tests E2E (`EndToEnd.Mcp.Tests`) que verifiquen `tools/list`, `resources/list` y colisiones de nombres al integrar nuevos hosts.

## Alternativas Consideradas

- **Monolito único exponiendo `/mcp`:** Descartado para preservar el aislamiento de despliegue, esquemas y dependencias entre módulos desde el inicio.
- **Un endpoint MCP público por cada host de dominio:** Descartado porque multiplica la configuración en el cliente LLM, duplica la validación de seguridad en cada borde y fragmenta el contexto conversacional.
