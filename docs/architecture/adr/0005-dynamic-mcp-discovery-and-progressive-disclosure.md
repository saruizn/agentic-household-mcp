# ADR-0005: Descubrimiento Dinámico MCP, Rutas Segmentadas y Carga Progresiva por Sesión

- **Estado:** Aceptada
- **Fecha:** 2026-12-16
- **Extiende:** [ADR-0001](0001-gateway-yarp-mcp-facade.md)

## Contexto

La fachada pública `/mcp` comenzó agregando de forma estática todas las *Tools* y *Resources* de todos los módulos registrados (`Core` + `Finance` = 9 tools). Conforme el sistema incorpora nuevos dominios (`Pantry`, y futuros módulos como tareas o calendario):

1. Exponer todas las *Tools* globales a todos los usuarios degrada la selección de herramientas del LLM, infla la ventana de contexto y acerca el catálogo al techo operativo de `< 15` tools aunque un usuario concreto no tenga activos esos módulos.
2. En arquitecturas multi-agente, algunos flujos prefieren subagentes especializados aislados por dominio en lugar de un único asistente generalista.
3. En una misma conversación sobre `/mcp`, la mayoría de turnos se concentran en un módulo cada vez, por lo que cargar de inicio esquemas de módulos que aún no se han abierto añade ruido innecesario.

## Decisión

Evolucionar `Gateway` y `Core` sin acoplar módulos ni añadir bases de datos al Gateway mediante **tres capas combinadas**:

1. **Catálogo declarativo y visibilidad filtrada por usuario (`ModuleCatalog` + `UserModuleAccessService`):**
   - `BuildingBlocks.Contracts` define `ModuleCatalog` (`Name`, `UriScheme`, `Description`, `EntryResourceUriTemplate`, `IsAlwaysEnabled`).
   - `Core` expone `availableModules` dentro de `core://context/me` y `core://workspaces/{workspaceId}` para que el agente conozca los módulos instalables y pueda activarlos con `update_workspace_context`.
   - En `/mcp`, el Gateway consulta `GET /api/core/context/me` reenviando el mismo JWT Bearer (cacheado brevemente por `userId` e invalidado al instante tras mutaciones en Core) y **oculta por completo** *Tools*, *Resources* y *ResourceTemplates* de módulos no activos para ese usuario.
   - `McpToolRouteRegistry` mantiene instantáneas atómicas **por backend**, impidiendo que el descubrimiento restringido de un usuario sobreescriba rutas de módulos usados por otros.

2. **Carga progresiva por sesión MCP (`Progressive Tool Disclosure` en `/mcp`):**
   - Las rutas HTTP MCP operan con sesiones (`HttpServerSessionMode.Stateful`, manteniendo `Backend` hosts *stateless*) e informan `ServerCapabilities` con `Tools.ListChanged = true` y `Resources.ListChanged = true`, además de `ServerInstructions` alineadas con *Resource-First*.
   - Al abrir sesión en `/mcp`, el usuario ve inicialmente las **4 tools de `Core`**. Si tiene módulos activos adicionales todavía dormidos en esa sesión (`McpSessionStateStore`, aislado por `(SessionId, UserId)`), el Gateway añade una única meta-tool útil **`open_module_context(module, workspaceId?)`** cuya descripción enumera solo sus módulos dormidos.
   - El desbloqueo en la sesión ocurre de dos formas naturales:
     - **Implícita (0 turnos extra):** al leer cualquier `Resource` válido de un módulo activo (ej. `finance://workspaces/{id}/summary`), el Gateway desbloquea todas las *Tools* de ese módulo en la sesión y emite **`notifications/tools/list_changed`**.
     - **Explícita útil:** al invocar `open_module_context`, el Gateway desbloquea el módulo, lee su *Resource* de entrada (`EntryResourceUriTemplate`) si aplica, emite `notifications/tools/list_changed` y devuelve la respuesta en formato estándar de 3 partes.
   - Configurable mediante `McpFederation:DiscoveryMode` (`Progressive` por defecto, o `ActiveModulesOnly` para clientes heredados que no refresquen ante `list_changed`).

3. **Rutas segmentadas por módulo para subagentes (`/mcp/{modulo}`):**
   - El Gateway mapea automáticamente `/mcp/{backend.Name}` para cada backend registrado (`/mcp/core`, `/mcp/finance`, futuros `/mcp/pantry`, etc.).
   - Cada ruta segmentada expone de forma directa todas las *Tools* del módulo dueño sin carga progresiva y añade acceso de **solo lectura a los Resources `core://`** (para resolver `workspaceId` y `memberId` sin sumar las tools de escritura de `Core`).
   - Intentar invocar una tool fuera de su ruta segmentada devuelve `[TOOL_NOT_AVAILABLE_IN_ROUTE]`.

## Guía Estándar para Incorporar Nuevos Módulos (ej. `Pantry`)

1. **Contratos (`BuildingBlocks.Contracts`):** asegurar su entrada en `ModuleCatalog` (`Name`, `UriScheme`, `Description`, `EntryResourceUriTemplate`) y eventos de integración necesarios.
2. **Aislamiento de módulo:** crear `<Modulo>.Domain`, `<Modulo>.Application`, `<Modulo>.Infrastructure` (BD propia + Outbox/Inbox) y `<Modulo>.Host` (`MapMcp("/mcp")` *stateless* + endpoints internos).
3. **Composición:** registrar BD y host en `src/AppHost`, ruta YARP `/api/<modulo>/*` y `McpBackendTarget` en `src/Gateway` (la ruta `/mcp/<modulo>` y la carga progresiva en `/mcp` se habilitan automáticamente).
4. **Tests:** cubrir los 4 niveles (`Unit`, `Architecture.Tests`, `Integration` con Testcontainers y `E2E` verificando `/mcp` y `/mcp/<modulo>`).

## Consecuencias

### Positivas
- El presupuesto inicial en `/mcp` se mantiene mínimo incluso con muchos módulos futuros (`Core` + máximo 1 tool de entrada mientras haya módulos dormidos).
- Refuerza estructuralmente el patrón *Resource-First*: leer contexto desbloquea las mutaciones del dominio sin turnos desperdiciados.
- Cubre en un único despliegue tanto asistentes todo-en-uno (`/mcp`) como subagentes especialistas (`/mcp/{modulo}`).

### Negativas / Mitigaciones
- **Afinidad de sesión en `/mcp`:** `Stateful` requiere enrutar peticiones con `Mcp-Session-Id` a la misma instancia del Gateway (o migrar al soporte de sesiones distribuidas si se escala horizontalmente); los hosts de dominio internos (`Core.Host`, `Finance.Host`, futuros) permanecen 100 % *stateless*.
- **Clientes antiguos sin soporte de `list_changed`:** mitigado mediante `McpFederation:DiscoveryMode = ActiveModulesOnly` y las rutas segmentadas directas `/mcp/{modulo}`.
