<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { loadExecutionLog, type AiReport } from '../api'
const props = defineProps<{ report: AiReport; reviewId?: string }>()
const usageGroups = computed(() => {
  const groups = new Map<string, AiReport['usage']>()
  for (const call of props.report.usage) {
    const stage = call.stage.split('/')[0] || 'sin etapa'
    const rows = groups.get(stage) ?? []; rows.push(call); groups.set(stage, rows)
  }
  const sum = (values: (number | null)[]) => values.every(v => v != null) ? values.reduce<number>((a, b) => a + b!, 0) : null
  return [...groups].map(([stage, rows]) => ({ stage, calls: rows.length, input: sum(rows.map(r => r.inputTokens)), cached: sum(rows.map(r => r.cachedInputTokens)), output: sum(rows.map(r => r.outputTokens)), cost: sum(rows.map(r => r.estimatedCost)) }))
})
const logError = ref('')
const loadingLogs = ref(new Set<number>())
const controller = new AbortController()
onBeforeUnmount(() => controller.abort())
async function fullLog(index: number) {
  if (!props.reviewId || loadingLogs.value.has(index) || !props.report.execution) return
  loadingLogs.value.add(index); logError.value = ''
  try {
    const step = props.report.execution.steps[index]!
    step.log = await loadExecutionLog(props.reviewId, index, controller.signal); step.logTruncated = false
  } catch (error) { if (!controller.signal.aborted) logError.value = error instanceof Error ? error.message : 'No se pudo cargar el registro.' }
  finally { loadingLogs.value.delete(index) }
}
const recommendations = { Approve: 'Sin bloqueos identificados', RequestChanges: 'Se recomiendan cambios', NeedsHumanReview: 'Requiere revisión humana' }
</script>

<template>
  <section class="ai-results" aria-label="Resultado de IA">
    <h3>{{ recommendations[report.recommendation] }}</h3>
    <p class="hint">Recomendación informativa. La decisión final se realiza en GitHub.</p>
    <p v-if="report.selection" class="hint">{{ report.selection.provider }} · Clasificación: {{ report.selection.classificationModel }} · Revisión: {{ report.selection.reviewModel }}</p>
    <article v-if="report.classification" class="finding">
      <span class="badge">{{ report.classification.category }}</span><strong>Clasificación del cambio</strong>
      <p>{{ report.classification.rationale }}</p><p>Alcance: {{ report.classification.scope }}</p>
      <p class="hint">Confianza declarada: {{ Math.round(report.classification.confidence * 100) }}% · Evidencia: {{ report.classification.evidence.join(', ') }}</p>
    </article>
    <h3>Especialistas y skills</h3>
    <article v-for="specialist in report.specialists" :key="specialist.specialist" class="finding"><strong>{{ specialist.specialist }}</strong><p>{{ specialist.summary }}</p></article>
    <p class="hint">{{ report.skills.map(s => `${s.id} v${s.version}`).join(' · ') }}</p>
    <template v-if="report.execution">
      <h3>Compilación y pruebas: {{ report.execution.status }}</h3><p class="hint">{{ report.execution.reason }}</p>
      <details v-for="(step, index) in report.execution.steps" :key="step.name" class="file"><summary>{{ step.name }} · {{ step.status }} · código {{ step.exitCode ?? 'no disponible' }}</summary><pre>{{ step.log }}</pre><button v-if="step.logTruncated && reviewId" type="button" :disabled="loadingLogs.has(index)" @click="fullLog(index)">Cargar registro completo</button></details>
      <p v-if="logError" role="alert">{{ logError }}</p>
    </template>
    <div v-if="report.limitations.length" class="alert"><strong>Limitaciones de cobertura</strong><ul><li v-for="(limitation, index) in report.limitations" :key="index">{{ limitation }}</li></ul></div>
    <h3>Consumo de IA</h3>
    <p v-if="report.efficiency" class="hint">Protocolo: {{ report.efficiency.protocolVersion }} · Bloques completados: {{ report.efficiency.completedBlocks }}/{{ report.efficiency.plannedBlocks }} · Reutilizados: {{ report.efficiency.reusedBlocks ?? 0 }} · Archivos incluidos: {{ report.efficiency.reviewableFiles }} · Excluidos: {{ report.efficiency.excludedFiles }}</p>
    <div class="usage-table"><table><thead><tr><th>Etapa</th><th>Llamadas</th><th>Entrada</th><th>Caché</th><th>Salida</th><th>USD estimado</th></tr></thead><tbody><tr v-for="usage in usageGroups" :key="usage.stage"><td>{{ usage.stage }}</td><td>{{ usage.calls }}</td><td>{{ usage.input ?? 'N/D' }}</td><td>{{ usage.cached ?? 'N/D' }}</td><td>{{ usage.output ?? 'N/D' }}</td><td>{{ usage.cost == null ? 'N/D' : usage.cost.toFixed(6) }}</td></tr></tbody></table></div>
    <p class="hint">Commit revisado: {{ report.headSha ?? 'no disponible' }}. Los importes son estimados; N/D indica información no reportada.</p>
  </section>
</template>
