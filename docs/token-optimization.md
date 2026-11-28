# Protocolo eficiente para comparar repositorios

Se conservan la clasificación del cambio y los especialistas. Los análisis nuevos
usan `efficient-v3`; los parciales anteriores conservan su plan y se retoman sin
invalidar etapas exitosas. Los PR completados siguen excluidos, sin historial.
El estudio incluye exclusivamente PR fusionados. Los abiertos y cerrados sin merge
no llegan al contexto ni a la IA; la regla también se valida en solicitudes API
individuales. Para consultas SQL utiliza `AuditPullRequests.study_eligible = 1`,
uniendo las tablas de hallazgos y consumo por repositorio y número de PR.

El protocolo reduce contexto sin eliminar líneas añadidas o eliminadas del diff.
Conserva tres líneas cercanas y numera explícitamente las líneas originales.
Node y Vue reciben archivos distintos según los manifests y rutas del proyecto.
Los bloques de un especialista se agrupan hasta el presupuesto contado por el
modelo, reservando espacio para herramientas. Los archivos generados, binarios o
sin texto disponible permanecen registrados como exclusiones de cobertura.

La clasificación utiliza una muestra de hasta ocho rutas representativas y tres
fragmentos de patch acotados. Las respuestas se solicitan breves, sin imponer un
máximo artificial de hallazgos. La consolidación y deduplicación son locales.

## Medición controlada

`TokenOptimizationTests.PackingReducesModelCallsAndRepeatedInputWhileKeepingClassificationAndSpecialist`
usa 60 archivos sintéticos, un cliente simulado y el mismo presupuesto de entrada:

| Medida | Plan anterior | efficient-v3 |
| --- | ---: | ---: |
| Llamadas, incluida clasificación | 61 | 6 |
| Caracteres de entrada e instrucciones repetidos | 154073 | 60573 |
| Archivos incluidos | 60 | 60 |

Esta prueba comprueba la mecánica de agrupación. No estima ahorro de tokens reales,
precisión ni calidad del modelo, y no debe presentarse como resultado empírico del
paper. La medición real se obtiene del consumo informado por el proveedor.

## Datos del paper

Ejecuta `backend/SmartPRReview.Infrastructure/Persistence/token-efficiency.sql`
después de los scripts de persistencia existentes. Solo añade columnas nullable.

En `AuditPullRequests`: `protocol_version`, `protocol_hash`, `reviewable_files`,
`excluded_files`, `planned_blocks`, `completed_blocks`, `reused_blocks`,
`response_cache_hits` y `token_count_cache_hits`.

En `AuditUsage`: tokens/costo reales y, adicionalmente, `input_characters`,
`request_bytes` y `reserved_input_tokens`. Los caracteres son unidades UTF-16 del
input e instrucciones; los bytes representan el AiRequest normalizado completo,
no los bytes exactos del HTTP. Ambos son indicadores auxiliares. La entrada en
caché informada por el proveedor es distinta de reutilizar un bloque sin llamarlo.

El hash del protocolo incluye configuración, modelos y catálogo de instrucciones;
no depende del repositorio ni de los SHAs. Los SHA y habilidades activas se
conservan por separado para trazabilidad. Compara repositorios con el mismo hash
y separa los datos legacy cuando el protocolo difiera. `NULL` significa desconocido;
no equivale a cero. Analiza también cobertura, fallos y validación humana de los
hallazgos antes de interpretar diferencias de costo como mejoras de calidad.

Para lotes grandes, la interfaz descarga resultados sin parches y guarda cambios
de un PR por solicitud, después del inventario inicial. Las métricas agregadas
siguen describiendo el lote; los registros individuales permiten comparar el
estado persistido del repositorio completo sin volver a analizarlo.
