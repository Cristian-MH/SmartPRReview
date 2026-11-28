<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { completedPullRequests, listPullRequests, safeGitHubUrl, streamReview, type AiSelection } from '../api'
import { auditLabels, auditVerdict, type AuditEntry, type AuditVerdict } from '../mergeAudit'
import AiReviewResults from './AiReviewResults.vue'
import { saveAudit, type AuditRun } from '../auditExport'

const props = defineProps<{ location: string; token: string; ai: AiSelection; apiKey: string; disabled: boolean }>()
const running = ref(false)
const entries = ref<AuditEntry[]>([])
const total = ref(0)
const skipped = ref(0)
const message = ref('')
const repository = ref('')
const started = ref(false)
const run = ref<AuditRun>()
const persistenceError = ref('')
async function persist(changed?: AuditEntry, statusOnly = false) {
  if (!run.value) return
  await saveAudit(run.value, entries.value, changed, statusOnly)
  persistenceError.value = ''
}
let controller: AbortController | undefined
const groups = computed(() => (Object.keys(auditLabels) as AuditVerdict[]).filter(key => key !== 'unmerged').map(key => ({
  key, label: auditLabels[key], entries: entries.value.filter(e => auditVerdict(e) === key),
})))
async function analyzeAll() {
  if (running.value || props.disabled) return
  const input = { location: props.location, token: props.token, ai: { ...props.ai }, apiKey: props.apiKey }
  const current = new AbortController()
  controller = current
  running.value = true
  started.value = true
  entries.value = []
  total.value = 0
  skipped.value = 0
  repository.value = input.location
  persistenceError.value = ''
  run.value = { id: crypto.randomUUID(), repository: input.location, startedAt: new Date().toISOString(),
    status: 'running', ai: input.ai, cohort: [], listed: false }
  message.value = 'Consultando únicamente los PR fusionados…'
  try {
    await persist()
    const listed = (await listPullRequests(input.location, 'closed', input.token, current.signal, true)).filter(pull => pull.mergedAt != null)
    const completed = new Set(await completedPullRequests(input.location, current.signal))
    const pulls = listed.filter(pull => !completed.has(pull.number))
    skipped.value = listed.length - pulls.length
    total.value = pulls.length
    run.value.cohort = pulls
    run.value.listed = true
    await persist()
    for (const pull of pulls) {
      if (current.signal.aborted) break
      message.value = `Analizando PR #${pull.number} (${entries.value.length + 1}/${total.value})`
      const start = performance.now()
      try {
        const review = await streamReview(input.location, pull.number, input.token, input.ai, current.signal,
          event => { if (!current.signal.aborted) message.value = `PR #${pull.number}: ${event.message}` }, input.apiKey, { includeFiles: false })
        if (!current.signal.aborted) entries.value.push({ pull, review, durationMs: Math.round(performance.now() - start) })
      } catch (error) {
        if (current.signal.aborted) break
        entries.value.push({ pull, error: error instanceof Error ? error.message : 'No se pudo analizar el PR.', durationMs: Math.round(performance.now() - start) })
      }
      await persist(entries.value.at(-1))
    }
    message.value = current.signal.aborted ? 'Análisis cancelado. El resumen es parcial.' : 'Análisis finalizado.'
    run.value.status = current.signal.aborted ? 'cancelled' : 'completed'
  } catch (error) {
    run.value.status = current.signal.aborted ? 'cancelled' : 'failed'
    message.value = current.signal.aborted ? 'Análisis cancelado. El resumen es parcial.' :
      `No se pudo completar el análisis: ${error instanceof Error ? error.message : 'Error de conexión.'}`
  } finally {
    run.value.finishedAt = new Date().toISOString()
    try { await persist(entries.value.at(-1), true) }
    catch (error) { persistenceError.value = error instanceof Error ? error.message : 'No se pudo registrar la auditoría en SQL Server.' }
    running.value = false
  }
}
onBeforeUnmount(() => controller?.abort())
</script>

<template>
  <section class="panel merge-audit" aria-label="Auditoría de merges" :aria-busy="running">
    <div class="section-heading"><h2>Auditoría de merges</h2></div>
    <p>Analiza únicamente PR fusionados que estén pendientes o hayan fallado. Se excluyen los abiertos, los cerrados sin merge y los ya completados.</p>
    <button type="button" class="primary" :disabled="disabled || running" @click="analyzeAll">Analizar PR fusionados</button>
    <p v-if="persistenceError" class="alert" role="alert">{{ persistenceError }}</p>
    <button v-if="running" type="button" class="cancel-review" @click="controller?.abort()">Cancelar auditoría</button>
    <template v-if="started">
      <p class="hint">Repositorio: {{ repository }}</p>
      <p class="hint">El avance se guarda automáticamente. Si se interrumpe, se retoman las etapas pendientes sin repetir las ya completadas.</p>
      <p role="status" aria-live="polite">{{ message }} Revisados: {{ entries.length }} / {{ total }}. Pendientes: {{ total - entries.length }}. Omitidos por estar completados: {{ skipped }}.</p>
      <p class="hint">Evaluación retrospectiva de los commits del PR. Un merge correcto significa que el análisis completado no encontró bloqueos; no garantiza ausencia de defectos.</p>
      <div v-for="group in groups" :key="group.key" class="audit-group">
        <h3>{{ group.label }} ({{ group.entries.length }})</h3>
        <details v-for="entry in group.entries" :key="entry.pull.number" class="file">
          <summary>#{{ entry.pull.number }} · {{ entry.pull.title }}</summary>
          <p v-if="entry.pull.mergedAt">Merge: {{ new Date(entry.pull.mergedAt).toLocaleString('es') }}</p>
          <a v-if="safeGitHubUrl(entry.pull.webUrl)" :href="safeGitHubUrl(entry.pull.webUrl)" target="_blank" rel="noopener noreferrer">Ver PR en GitHub</a>
          <p v-if="entry.error || entry.review?.error" class="alert">{{ entry.error || entry.review?.error }}</p>
          <p>{{ entry.review?.summary }}</p>
          <article v-for="(finding, index) in entry.review?.findings ?? []" :key="index" class="finding">
            <strong>{{ finding.severity }} · {{ finding.filePath }}{{ finding.line ? `:${finding.line}` : '' }}</strong>
            <p>{{ finding.message }}</p>
          </article>
          <AiReviewResults v-if="entry.review?.ai" :report="entry.review.ai" :review-id="entry.review.id" />
        </details>
      </div>
    </template>
  </section>
</template>

<style scoped>
.merge-audit { padding: 24px; margin: 24px 0; }
.merge-audit > p { line-height: 1.6; }
.audit-group { margin-top: 24px; }
.audit-group h3 { font-size: 15px; }
.primary { margin-top: 12px; }
summary { overflow-wrap: anywhere; }
</style>
