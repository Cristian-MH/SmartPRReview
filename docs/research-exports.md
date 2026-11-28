# Tablas SQL para investigación

La auditoría registra automáticamente la información en `SmartPRResult`: al
iniciar, al obtener el listado de PR, después de cada revisión y al terminar o
cancelarse. No hay botón de guardado ni exportación. Cada `run_id` identifica el
estado único del repositorio, no un historial de ejecuciones. Los puntos de control actualizan ese estado
sin duplicar registros ni sobrescribir anotaciones humanas. Los PR aún no
revisados permanecen como pendientes. Si falla SQL, la auditoría se detiene y
muestra el error; el último punto de control confirmado permanece en la base.

Ejecuta `backend/SmartPRReview.Infrastructure/Persistence/audit-schema.sql` y luego
`audit-single-state.sql` en la base y configura `ConnectionStrings__SmartPRResult` en el backend, o usa
`appsettings.Persistence.local.json`. Requiere SQL Server 2016+ con nivel de
compatibilidad 130 o superior. El endpoint `POST /api/audits` guarda las siete
tablas de cada punto de control en una transacción: si falla una inserción, no
deja ese punto de control parcialmente actualizado. Cerrar la página detiene la
auditoría; los registros ya guardados permanecen y pueden tener estado `running`.

Ejecuta también `token-efficiency.sql` para las métricas por etapa y la firma del
protocolo. Consulta [optimización de tokens](token-optimization.md): los datos
`efficient-v3` deben distinguirse de los anteriores al comparar repositorios.

## Datos disponibles

| Tabla SQL | Unidad de observación y uso |
| --- | --- |
| dbo.AuditRuns | Un único registro de estado por repositorio; no conserva ejecuciones anteriores. |
| dbo.AuditMetrics | Métricas agregadas, con numerador y denominador para tasas y densidades. |
| dbo.AuditPullRequests | Una fila por repositorio y PR. Los completados se conservan; los fallidos se actualizan al reintentarlos. |
| dbo.AuditFindings | Hallazgo único por archivo, línea, categoría y mensaje; severidad, confianza declarada y campos de validación humana. |
| dbo.AuditUsage | Una fila por llamada/etapa reportada: proveedor, modelo, tokens, coste estimado y duración. |
| dbo.AuditLimitations | Limitaciones por revisión y especialista. |
| dbo.AuditSkills | Identificadores, versiones y hashes de las instrucciones utilizadas. |

El criterio de inclusión del estudio es `merged = 1`: se excluyen tanto abiertos
como cerrados sin fusionar. Ejecuta `merged-only-study.sql` para disponer de la
columna calculada `study_eligible`. Los datos anteriores de PR excluidos se
conservan para trazabilidad de costos, pero no pertenecen al conjunto del paper.
No se eliminan hallazgos ni resultados ya guardados.

Los PR completados se excluyen antes de iniciar nuevas revisiones, sin comprobar
otra vez sus commits ni modelos. Los fallidos y pendientes sí entran en el análisis.
No existe una tabla de historial. Las métricas agregadas describen el último lote
de PR pendientes/fallidos procesados, no intentos históricos; para agregados del
repositorio completo consulta `AuditPullRequests`.

Las claves para unir tablas son `run_id`, `repository`, `pr_number`.
No uses solo el número del PR para combinar repositorios. `finding_id` identifica
un hallazgo del estado guardado. Los nombres de columnas y métricas se mantienen
en inglés para facilitar scripts, tablas dinámicas y análisis estadístico.

## Comparaciones que puedes preparar

| Pregunta | Variables o métricas |
| --- | --- |
| ¿Con qué frecuencia se detectan problemas críticos en PR fusionados? | `critical_rate_among_attempted_merges`, numerador y denominador; reportar también merges inciertos, pendientes y cobertura. |
| ¿Qué repositorios presentan más bloqueos detectados? | `blocking_rate_among_attempted_merges`, separando críticos y otros bloqueos. |
| ¿Influye el tamaño del cambio? | `churn`, `changed_files`, `commits`, `critical`, `high`, categoría y tecnología por PR. |
| ¿Qué tipos de problemas aparecen? | Distribución de categoría y severidad en Findings, deduplicada por ejecución. |
| ¿Cuánto cuesta analizar un repositorio? | Usage, coste estimado, tokens, `prs_with_known_cost`, mediana de duración y tasa de finalización. |
| ¿Qué limita los resultados? | Limitations, estado de ejecución, revisiones fallidas, pendientes y SHAs ausentes. |
| ¿Los hallazgos son válidos? | Anotaciones humanas independientes en Findings; contrastar decisiones humanas en PRs. |

`churn = additions + deletions`. La densidad es hallazgos por 1000 líneas
modificadas, no defectos por KLOC del repositorio. La métrica agregada de densidad
usa solo revisiones Completed con tamaño conocido y divide sumas, no promedios
de densidades individuales. La mediana de duración utiliza intentos con duración
registrada, incluidos errores. Una ejecución cancelada puede tener consumo de una
solicitud interrumpida que no se llegó a registrar.

Las tasas son fracciones entre 0 y 1. Las fechas son ISO UTC; tiempos de ejecución
en milisegundos y tiempo hasta el merge en horas. `NULL` indica desconocido
o no aplicable. Un denominador cero produce `NULL`. Costes y tokens totales
quedan en `NULL` si alguna llamada necesaria no informa el dato; no deben interpretarse
como cero. Los costes son estimaciones del proveedor/configuración, no facturación.

## Protocolo sugerido para el paper

1. Define criterios de inclusión de repositorios, ventana temporal y unidad de
   análisis antes de revisar resultados. La función actual lista todos los estados;
   para una ventana temporal, filtra por fechas de PR de forma idéntica en el análisis.
2. Mantén modelos, hashes de skills, configuración del runner y criterios de
   clasificación comparables. Guarda la revisión de la aplicación y configuración
   del servidor junto con los datos, sin credenciales. Estos últimos no se
   capturan automáticamente en las tablas.
3. Reporta por repositorio: PR listados, intentados, completos, fusionados, críticos,
   otros bloqueos, inciertos y pendientes. No elimines silenciosamente los fallos.
   Estratifica por tamaño, categoría y tecnología para contextualizar diferencias.
4. Valida una muestra con personas revisoras independientes. Completa
   `human_verdict`, `human_valid`, `human_reviewer_id` y `human_notes`. Define una
   rúbrica, registra desacuerdos y resuélvelos mediante adjudicación.
5. Calcula precisión solo después de validar hallazgos. Estimar recall exige además
   buscar defectos que el sistema no detectó en una muestra revisada independientemente.
   El acuerdo entre la IA y el merge histórico no es una medida de exactitud.
6. Reporta incertidumbre y dependencia entre PR del mismo repositorio. Esta aplicación
   no conserva historial ni repite los PR completados para comparar ejecuciones.

Los veredictos son predicciones retrospectivas sobre los commits disponibles,
no etiquetas de verdad ni evidencia causal de daño. `correct` significa revisión
completa, Approve, ejecución Passed y ausencia de limitaciones; `critical` identifica
al menos un hallazgo crítico incluso si otra parte de la revisión falló. Los PR
no fusionados tienen veredicto `unmerged`, pero conservan hallazgos y recomendación.
La confianza declarada por la IA no equivale a una probabilidad calibrada.

El guardado no incluye tokens de GitHub ni claves de IA. Los textos del PR y los
hallazgos se guardan como texto parametrizado, incluso si empiezan con `=`.
Los mensajes, títulos, resúmenes y notas usan `nvarchar(max)` sin el límite de
32767 caracteres de Excel. Estas tablas de auditoría no incluyen patches,
prompts originales ni logs completos de ejecución. La metodología está descrita
en este documento.

```sql
SELECT r.repository, r.status, p.pr_number, p.review_status, p.verdict
FROM dbo.AuditRuns r
JOIN dbo.AuditPullRequests p ON p.run_id = r.run_id
WHERE p.study_eligible = 1
ORDER BY r.started_at_utc DESC, p.pr_number;
```
