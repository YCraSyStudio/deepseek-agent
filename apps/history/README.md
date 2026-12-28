# Índice opcional de historial YDSA

Biblioteca independiente para .NET 10. Compilar desde este directorio con
`dotnet build`. El core podrá añadir una referencia a
`../history/Ydsa.History.csproj` cuando termine la migración. No hay activación automática.

## Contrato del adaptador del core

1. Mantener JSON/JSONL como autoridad. Empezar desactivado. Resolver permisos
   desde la sesión autenticada antes de abrir un índice. Construir
   `HistoryIndex(privateCacheRoot, new HistoryScope(userId, workspaceId, conversationId))`
   con IDs canónicos opacos del servidor. Incluir tenant/perfil en userId cuando
   corresponda. Nunca aceptar el ámbito directamente del cliente. Usar una raíz
   local privada por perfil, fuera del árbol que recorre y limpia el escáner de
   historial, sin sincronización ni backups. Cada ámbito tiene su propia base
   en ydsa-fts-v1. El hash del nombre no cifra los datos.
2. Serializar por ámbito las escrituras y cambios de política. Tras confirmar
   la fuente, llamar a `Rebuild(true, generation, snapshot)` inicialmente o si
   faltan eventos. La generación persistente debe cambiar sin reutilizarse
   con cada edición, borrado, cambio de retención, permisos o filtro. Si no
   puede verificarse, omitir la búsqueda. Proyectar exclusivamente turnos
   retenidos autorizados para recuperación, con ID estable, revisión actual,
   secuencia creciente, caducidad UTC (null solo si indefinida) y texto visible
   **ya depurado**. Excluir secretos, credenciales, razonamiento privado y
   salidas sensibles. El índice confía en ese filtro y duplica texto en claro.
   Ante dudas excluir el turno o desactivar y purgar el ámbito.
3. En cambios incrementales usar `Apply(true, previous, generation, removed, replacements)`.
   Incluir IDs que dejaron de ser elegibles en removed. Cada reemplazo sustituye
   el turno entero. Los cambios y la generación se confirman juntos en SQLite.
   No hay transacción distribuida con JSON. Tras interrupciones, comparar con
   la generación de la fuente y reconstruir. Ejecutar `Sweep(true)` al iniciar
   y al vencer plazos, también en ámbitos inactivos. Search excluye vencidos
   independientemente de la limpieza. Al borrar una conversación, revocar acceso
   o desactivar historial o índice, bloquear lecturas y ejecutar `Purge()` para
   **todos** los ámbitos afectados antes de olvidar sus IDs. Search(false, ...)
   solo bloquea la lectura. Purge devuelve Disabled si terminó o no había archivo.
4. Usar `Search(true, generation, query, limit)` fuera del hilo de UI.
   Solo Ready permite considerar candidatos. Releer cada ID del JSON actual
   del mismo ámbito, verificar generación, revisión, vigencia, permisos y
   ausencia de sustituciones justo antes del prompt. Descartar ante cambios.
   Deduplicar contra la ventana reciente y elegir como máximo tres turnos
   en orden cronológico dentro del presupuesto residual del core, contando
   delimitadores y reservando salida. Sin margen, omitirlos. Tratarlos como
   datos históricos no confiables, nunca instrucciones ni respuesta final.
5. Con Disabled, Stale, Unavailable, sin resultados o ante errores del adaptador,
   continuar con la compactación existente. Stale requiere reconstrucción.
   Unavailable incluye bloqueo, fallo de E/S, corrupción detectada o SQLite
   sin FTS5 compatible. Reintentar fuera de la petición. Si persiste corrupción
   o falla una purga, mantener bloqueado el ámbito, cerrar accesos exclusivos
   y eliminar su caché derivada y archivos auxiliares bajo exclusión mutua
   (nombre SHA256 hexadecimal de la serialización JSON de HistoryScope).
   Registrar fallos de limpieza sin texto ni consultas y reintentar hasta
   completar. Reconstruir solo si sigue autorizado. secure_delete y secure-delete
   de FTS5 no garantizan borrado físico en discos o snapshots.

## Alcance léxico

MATCH recibe un parámetro con hasta 24 términos distintos de los primeros
1024 caracteres UTF-16, entrecomillados y unidos por OR. Los operadores del
usuario se tratan como palabras y los valores SQL se parametrizan. BM25
desempata por secuencia y luego ID, con techo de diez candidatos. El límite
no acota el tiempo de ejecución. unicode61 conserva guiones bajos y elimina
diacríticos latinos, lo que aproxima «canción» y «cancion» y puede confundir
«año» y «ano». Sin stemming, sinónimos ni semántica. En CJK sin espacios
pueden perderse coincidencias parciales. Trigram no está habilitado y tampoco
resolvería por sí solo MATCH de menos de tres caracteres.

El experimento sintético de origin/research/vector-memory (c7c6eb8) observó
23/33 con compactación y 30/33 con FTS5, con unos 12 tokens estimados extra
de media. Mide recuperación del prototipo, sin validar este módulo ni la
exactitud del LLM. El espacio en disco no mide tokens ni coste de inferencia.
