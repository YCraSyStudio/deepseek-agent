# Estado de la migración del motor a .NET 10

Base de referencia de TypeScript en `develop` — `f936181`. La reorganización de
`android/mobile-mvp-rebased` (`4a676b2`) sitúa la referencia en `apps/vscode/src`.
El plan de fases de `wiki/architecture/agent-core-migration.md` es histórico.

## Integración (2026-12-28)

La rama `feat/aspnet-core-final` conserva el checkout recuperado de la migración
(`2ffea1708bbf97f2a7212084e99eb3f7eb098914`) y agrega los módulos compilados
de forma independiente:

- [`sandbox`](sandbox/README.md): ejecución Linux y broker de snapshots/importaciones.
- [`sandbox.windows`](sandbox.windows/README.md): backend MXC opcional y broker de
  lectura/captura Windows.
- [`history`](history/README.md): índice SQLite FTS5 derivado del historial autorizado.
- [`persistent`](persistent/README.md): motor de objetivos persistentes, presupuesto,
  verificación, cancelación y reconciliación de operaciones interrumpidas.

La entrada de producción de la extensión (`apps/vscode/src/Extension.ts`) ya
registra únicamente el cliente del servicio. Se conserva el motor TypeScript
anterior como referencia y para sus pruebas. El inventario de paridad de abajo
describe la fase anterior y no acredita paridad funcional del cliente actual.

Los cuatro módulos nuevos están en el mismo árbol Git, pero no se activan aún
desde el motor/servicio: `Program.cs` sigue registrando `SnapshotToolBroker`.
Queda implementar los adaptadores y políticas de autorización, enlazar el índice
al almacenamiento, y registrar el coordinador Persistent con el proveedor y el
ejecutor de herramientas. No habilitar un backend nativo sin validación en su
sistema; el servicio ASP.NET todavía exige activación por socket de Linux.

Validación de esta integración: .NET SDK 10.0.405 compiló en Release el servicio,
motor, relay SSH, sandbox Linux/Windows, historial y Persistent con cero errores
y advertencias. Node 26.15.1 y npm 11.21.3 (distribuido con Node) completaron
`npm run compile` y `npm run build`. No se ejecutaron ni modificaron pruebas. No
se compiló Android ni se ejecutaron el servicio, proveedores o sandboxes nativos.
Esta es una rama de integración de código, no una versión de producción.

## Inventario histórico de la migración previa

## Activación y propiedad de datos

En Linux, con el servicio de usuario instalado, el proceso del extension host puede
arrancar con `YCRASY_AGENT_RUNTIME=dotnet`. La activación registra `RuntimeView`
y sale antes de construir el coordinador TypeScript. La configuración es de
proceso. Un proyecto abierto en el editor no elige el motor. Si falta el servicio
se informa de la desconexión. La activación predeterminada sigue usando el motor
anterior durante la transición, para preservar las herramientas existentes.

El servicio acepta un socket Unix de systemd en modo 0600. La cuenta del sistema
es la frontera de confianza. Otros procesos de esa misma cuenta también tienen
acceso al socket. La sesión de SSH utiliza un ticket de un uso y cookie HttpOnly.
El relay crea el identificador de canal y no reenvía las rutas administrativas.
Los canales separan los eventos en vivo, la cancelación y el historial privado.
El historial persistente y la configuración son compartidos por la cuenta.

El directorio de datos del servicio usa `YCRASY_AGENT_HOME` o `~/.ycrasy-agent`.
En ausencia de `runtime-settings-v1.json` se leen los valores reconocidos de
`settings.json`. Las escrituras se dirigen al nuevo archivo. Los chats se guardan
en `runtime-chats-v1` y los borradores en `runtime-draft-*.json`. Estos archivos
contienen texto y pueden contener adjuntos. Requieren almacenamiento privado.
Solo las credenciales del proveedor utilizan cifrado de systemd. El modo privado
mantiene sus turnos en la memoria del servicio hasta su eliminación o reinicio.

## Inventario de paridad

| Referencia de TypeScript | Implementación de .NET | Límites para sustituir el motor anterior |
| --- | --- | --- |
| GenerationCoordinator, ResourceGovernor | GenerationService serializa por chat, limita la concurrencia y admite redirección y cancelación por canal, conversación y generación | Falta una política de memoria global y drenaje de todas las sesiones al detener el servicio |
| ConversationStorage, HistoryManager | Escrituras atómicas, índice obtenido de los archivos, paginación, eliminación por ID y archivo histórico de consulta | Cada escritura serializa una conversación entera. Faltan retención automática, migración completa y selección persistente entre dispositivos |
| GenerationCheckpointStore, ChatDraftStore | Cola persistida antes del envío, checkpoints parciales durante el flujo, recuperación y consumo de borradores sin reenvío automático | No se reanuda una llamada de herramienta interrumpida. Se pierde la parte posterior al último checkpoint |
| ContextBudget, ContextCompaction | Reserva de salida y margen por modelo, estimación UTF-8, recorte de turnos completos y extractos locales manuales o automáticos | Faltan resumen semántico, compactación de archivos y continuidad avanzada durante ciclos de herramientas |
| DeepSeekProvider, Usage | SSE, razonamiento, límites de salida y tiempo, llamadas fragmentadas, contadores por fase, consulta de modelos y errores sin cuerpo del proveedor | Faltan costes, revisores, visión y recuperación de razonamiento excesivo. Las solicitudes de generación no se reintentan automáticamente |
| ToolRegistry, ToolHost | IToolBroker y SnapshotToolBroker ofrecen list_workspace, read_file y search_content sobre texto aportado en ese turno | Sin acceso al árbol real, ejecución, Git, navegador, parches, restauración de archivos, aprobación interactiva ni sandbox nativo |
| SettingsManager, SecretsManager | Configuración versionada, claves por origen, estado de credencial y transporte administrado por socket | La rama del cliente .NET no importa automáticamente SecretStorage. Los ajustes de funciones ausentes no habilitan esas funciones |
| WebviewProvider, contratos v5 | RuntimeView y relay SSH comparten el protocolo, la webview y los eventos de ASP.NET | Quedan comandos del editor, sugerencias, adjuntos visuales y transición interactiva del historial. Falta validación nativa |

## Importación explícita del historial

La ruta local `POST /api/history/import` recibe un ZIP de una conversación con
`manifest.json` y los fragmentos numerados desde `0.json` en la raíz. Requiere
`Content-Type: application/zip`, longitud conocida y `X-YcraSy-Import: archive-v1`.
El límite es de 64 MiB tanto para el ZIP como para los datos descomprimidos.
La cuenta debe proporcionar una copia cerrada y coherente. El servicio nunca
extrae rutas, no recorre el perfil anterior y devuelve conflicto si ya existe el
identificador. Conserva ID, título, modelo, fechas, roles y texto. No importa
credenciales, estado interno del proveedor, archivos binarios ni autorizaciones.
El archivo importado se puede consultar y eliminar. Para generar se requiere
una conversación nueva. Conservar la copia original para los datos no migrados.

## Frontera de ejecución pendiente

El adaptador del editor recibe solo copias del documento abierto o la selección
tras confirmación. El broker compara etiquetas exactas y trabaja sobre esos
bytes. Ningún modo concede acceso implícito a rutas del host. Para ampliar esta
frontera hace falta enlazar la identidad de la ventana, la revisión del workspace,
el permiso y la operación a una capacidad que siga siendo válida al utilizarla.
Un escaneo previo de nombres no garantiza la identidad de los archivos durante
una mutación concurrente ni el aislamiento de enlaces duros externos.

Antes de activar el cliente por defecto quedan pendientes la compatibilidad de
datos y herramientas anteriores y la validación de extremo a extremo. La única
verificación de esta fase fue compilación. No se inició el servicio ni se usaron
credenciales, perfiles o llamadas del proveedor para verificarlo.
