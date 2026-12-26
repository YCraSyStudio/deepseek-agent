# Memoria de programación en YCraSy DeepSeek Agent

**Recomendación experimental para fcb7a6f.** Mantener los JSON como fuente de verdad. Evaluar primero un índice FTS5 local, opcional y reconstruible para complementar el resumen. No hay evidencia suficiente para migrar el almacenamiento, sustituir el contexto completo o incorporar un modelo de embeddings. El ahorro procede de seleccionar texto. Un cambio de soporte por sí solo ahorró cero tokens en las 45 comparaciones byte a byte.

## Resultados

Media de entrada sobre 45 preguntas por variante, incluidas las negativas. La cobertura cuenta preguntas con todas las frases de evidencia requeridas presentes literalmente en el prompt, entre las 33 contestables. Es una medida de disponibilidad de información. **No se generaron respuestas ni se midió su exactitud.**

| Contexto | Tokens estimados | Cobertura completa | Incluye dato obsoleto / 6 | Solo obsoleto / 6 |
| --- | --: | --: | --: | --: |
| JSON completo | 16 651,5 | 33/33 | 6 | 0 |
| SQLite completo | 16 651,5 | 33/33 | 6 | 0 |
| Compactación manual local | 9 214,6 | 23/33 | 4 | 0 |
| Resumen local + FTS5 sin duplicados completos | 9 226,8 | 30/33 | 5 | 0 |
| Últimos 20 mensajes | 1 737,5 | 3/33 | 0 | 0 |
| Últimos 20 + FTS5 | 1 821,3 | 24/33 | 3 | 0 |
| Últimos 20 + coseno léxico | 1 818,1 | 24/33 | 6 | 3 |
| Últimos 20 + fusión léxica | 1 821,3 | 24/33 | 3 | 0 |

- FTS5 con ventana reduce la entrada estimada un 89,1 % frente al historial completo y un 80,2 % frente al resumen local. Pierde nueve casos frente al completo. La ventana sola explica casi todo el ahorro.
- La compactación local preserva los extremos hasta 24 000 bytes. Según la posición inicial de las notas (turnos 2, 75 y 149, desde cero) cubre 11, 1 y 11 de 11. Añadir FTS5 sube el centro a 8/11 por 12,3 tokens más de media global. Se probó añadir extractos ausentes al final del resumen, sin buscar más candidatos al descartar duplicados. Este orden puede confundir la cronología.
- FTS5 y la fusión con ventana cubren 6/6 decisiones, 6/6 identificadores, 6/6 preguntas de dos turnos, 3/3 recientes, 3/6 actualizaciones y 0/6 paráfrasis. El término genérico «suite» atrae distractores y se pierde el cambio a vitest. El coseno llega a mostrar solo el valor antiguo en tres casos. Recuperar por relevancia requiere comprobar sustituciones y fechas antes de usar los datos.
- En las 30 consultas con evidencia antigua, los tres buscadores dan recall@3 macro 0,70 y precisión@3 de 0,30 (27 aciertos / 90 posiciones, huecos incluidos). La precisión sobre fragmentos efectivamente devueltos es 27/51. Se cuentan ambos turnos necesarios y solo el dato vigente en las correcciones. En 3/12 negativos cada buscador devuelve distractores sobre facturación. No inferir abstención del lector a partir de listas vacías.
- En cada perfil se insertó un marcador en otro workspace con el mismo identificador de chat y se eliminó una conversación del workspace activo antes de consultar. Cero marcadores ajenos o borrados en prompts. También se comprueba la búsqueda directa. Son pruebas de filtrado y borrado lógico del prototipo. No cubren WAL, recuperación física, carreras, reindexado ni reasignación. FTS5 comparte estadísticas entre filas. En producción conviene separar índices por workspace, excluir incógnito, invalidar ediciones y borrados antes de consultar y verificar cada referencia contra el JSON vigente.

## Reproducción sin red

Desde la raíz de este worktree, con Node 26.13.1 LTS, npm 12.2.3, SQLite 3.54.1 integrado con FTS5 y TypeScript 6.0.3. El cargador busca TypeScript local y admite la copia ya instalada con Angular CLI global en este equipo. No instala nada. Cada proceso usa perfiles efímeros dentro de scripts/memory, restaura el entorno y limpia sus archivos. Las salidas redirigidas de ejemplo se conservan.

```bash
node scripts/memory/run.mjs > scripts/memory/repeat.json
node -e 'const a=require("./scripts/memory/results.json"), b=require("./scripts/memory/repeat.json"); for(const k of ["results","trials"]) require("node:assert/strict").deepEqual(a[k],b[k])'
node scripts/memory/run.mjs --prompts > scripts/memory/prompts.jsonl
```

[Resultados por pregunta](results.json) y [fixtures](fixtures.mjs). Se verificó la igualdad de métricas y observaciones en ejecuciones sucesivas. Los tiempos, RSS y algunos tamaños pueden variar. El corpus contiene 200 pares sintéticos en inglés por perfil, 15 preguntas idénticas en tres posiciones. Son pruebas de sensibilidad correlacionadas con distractores repetitivos. No equivalen a 45 preguntas independientes ni al corpus preliminar de 24 015 tokens. Las categorías proceden de [LongMemEval](https://arxiv.org/abs/2410.10813) y [LoCoMo](https://snap-research.github.io/locomo/), especialmente actualizaciones, abstención, preguntas temporales y evidencia distribuida. No se ejecutaron esos datasets ni se usaron chats reales.

Se ejercitaron ConversationState, escritura y lectura reales de ConversationStorage (manifest y un chunk), el manejador ManualCompaction.compact con proveedor simulado que falla, persistencia del resumen, creación del mensaje de sistema y assessRequestBudget. El control SQLite almacena el objeto en una fila JSON y vuelve a construir los mensajes. El harness reproduce la envoltura del resumen y usa una pregunta fija por caso, sin reloj, herramientas, archivos o instrucciones del proyecto. No se arrancó VS Code ni se ejecutó el flujo de generación completo. Se midió el fallback local, sin resumen remoto ni su coste auxiliar. Ningún prompt alcanzó el umbral automático de 759 897 tokens para deepseek-flash con salida reservada de 128. El estimador usa bytes UTF-8 del JSON de mensajes y herramientas divididos entre tres, redondeando hacia arriba, sin calibración. No son tokens facturados.

Cada buscador opera sobre los 190 turnos antiguos y conserva aparte los diez recientes. FTS5 usa OR y BM25, conserva guiones bajos y desempata por recencia. El otro método calcula coseno de vectores dispersos de presencia con IDF suavizado en memoria. La fusión suma recíprocos de rango con constante 60 sobre los primeros diez de cada lista. Se ordenan cronológicamente hasta tres turnos recuperados antes de la ventana. **Ambas señales son léxicas**. No había pesos utilizables de embeddings o lector local en las ubicaciones comprobadas. La presencia de llama.cpp por sí sola no permite inferencia. No se descargaron pesos ni se hicieron llamadas de pago.

## Recursos y caché

Linux x64, 90 muestras calientes por operación, dos rondas iniciales excluidas por perfil y orden rotatorio. p50/p95 en ms de JSON 0,237/0,386, SQLite 0,104/0,153, FTS5 0,063/0,180, coseno 0,018/0,042 y fusión 0,077/0,188. La lectura JSON valida y normaliza, SQLite solo lee y parsea con conexión abierta. El ranking no incluye la creación del prompt ni inferencia. No extrapolar a latencia del usuario. Construcción conjunta FTS5 y vectores entre 6,0 y 7,6 ms. Compactación simulada con persistencia entre 4,1 y 6,5 ms.

JSON ocupó 98 296–98 347 bytes, SQLite de control 90 112 y el índice FTS5 adicional 102 400, incluidas páginas libres. El prototipo duplica texto y aproximadamente duplica disco sobre JSON. RSS máximo global de 208 664 KiB, incluido compilador y todas las variantes. No permite atribuir memoria incremental ni estimar la de un modelo denso. Para N vectores float32 de dimensión d, solo sus valores ocuparían 4 × N × d bytes.

[DeepSeek documenta la reutilización de prefijos persistidos](https://api-docs.deepseek.com/guides/kv_cache). Un historial que crece por el final puede conservar más aciertos que una ventana móvil o un resumen variable al principio. Mantener el prefijo estable y probar los recuerdos delimitados como datos no confiables cerca de la consulta. Medir por secuencia fría y caliente prompt_cache_hit_tokens, prompt_cache_miss_tokens y completion_tokens, también para resúmenes. Coste = (hits × precio hit + misses × precio miss + salida × precio salida) / millón con tarifas por millón. No se observaron hits, costes ni ahorros monetarios reales.

## Siguiente evaluación propuesta

1. Presupuesto inicial de 0 USD, CPU local, máximo dos horas y 360 respuestas de hasta 128 tokens (46 080 de salida). Verificar antes con el tokenizador real que cabe la entrada más larga sin truncarla. Usar un único lector instruct con ventana suficiente, plantilla, revisión, cuantización, semilla, temperatura cero y límites fijos. Reiniciar contexto por pregunta, aleatorizar el orden pareado y no pasar al lector los identificadores, respuestas de referencia ni metadatos de variante.
2. El exportador entrega una línea por solicitud. Conservar id fuera del modelo. Producir una línea JSON por respuesta con id y answer de tipo texto. Ejecutar `node scripts/memory/score.mjs < scripts/memory/answers.jsonl`. El evaluador requiere cobertura total y mide coincidencia exacta ignorando mayúsculas y espacios externos. Auditar equivalencias válidas a ciegas y revisar contradicciones y UNKNOWN aparte. La comprobación del evaluador con las propias etiquetas fue solo una prueba de software.
3. En una segunda fase, con pesos locales aprobados, sustituir el coseno léxico por embeddings densos normalizados y repetir también la fusión, conservando FTS5 de control, k, ventana y límites. Registrar revisión, instrucciones de codificación, dimensiones, latencia fría, RSS incremental y coste de reindexar. Reservar un conjunto independiente, multilingüe y con cambios de workspace. Separar umbrales de desarrollo y prueba. Si se autoriza posteriormente medir DeepSeek, comparar con su resumen real y contabilizar consultas auxiliares.
4. Criterios propuestos antes de activar la función: cero fugas, cero respuestas basadas solo en hechos sustituidos, ninguna pérdida en identificadores o abstención, mejora de al menos 5 puntos de exactitud frente a compactación en un conjunto independiente con intervalo pareado del 95 % por conversación que excluya cero, y p95 extra local inferior a 50 ms. Para sustituir contexto exigir además al menos 30 % menos coste medido y pérdida inferior a 2 puntos frente al completo. Ampliar la muestra si el intervalo no permite decidir. Verificar compatibilidad de node:sqlite y FTS5 en el Extension Host objetivo antes de elegir tecnología.
