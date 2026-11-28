import type { AiSelection, PullRequestSummary, Review } from './api'
import { auditVerdict, type AuditEntry } from './mergeAudit'

export interface AuditRun {
  id: string; repository: string; startedAt: string; finishedAt?: string
  status: 'running' | 'completed' | 'cancelled' | 'failed'
  ai: AiSelection; cohort: PullRequestSummary[]; listed: boolean
}
type Cell = string | number | boolean | null
type Row = Record<string, Cell>
export function uniqueFindings(review?: Review): Review['findings'] {
  const found = new Map<string, Review['findings'][number]>()
  for (const f of [...(review?.findings ?? []), ...(review?.ai?.specialists.flatMap(s => s.findings) ?? [])]) {
    const key = JSON.stringify([f.filePath, f.line, f.category, f.message])
    if (!found.has(key) || found.get(key)!.confidence < f.confidence) found.set(key, f)
  }
  return [...found.values()]
}
const ratio = (n: number, d: number) => d ? n / d : null
const sumKnown = (values: (number | null)[]) => values.length && values.every(v => v != null) ? values.reduce<number>((a, b) => a + b!, 0) : null

export function auditTables(run: AuditRun, entries: AuditEntry[], includeDetails = true) {
  const common = { schema_version: '1.0', run_id: run.id, repository: run.repository }
  const byNumber = new Map(entries.map(e => [e.pull.number, e]))
  const prs: Row[] = run.cohort.map(pull => {
    const entry = byNumber.get(pull.number)
    const review = entry?.review
    const ai = review?.ai
    const findings = uniqueFindings(review)
    const usage = ai?.usage ?? []
    const changed = review?.pullRequest
    const churn = changed ? changed.additions + changed.deletions : null
    return { ...common, pr_number: pull.number, title: pull.title, url: pull.webUrl,
      state: pull.state, draft: pull.isDraft, merged: !!pull.mergedAt,
      created_at_utc: pull.createdAt, merged_at_utc: pull.mergedAt, closed_at_utc: pull.closedAt,
      hours_to_merge: pull.mergedAt ? (Date.parse(pull.mergedAt) - Date.parse(pull.createdAt)) / 3600000 : null,
      review_id: review?.id ?? null, review_status: review?.status ?? (entry ? 'Error' : 'Pending'),
      verdict: entry ? auditVerdict(entry) : 'pending', recommendation: ai?.recommendation ?? null,
      provider: ai?.selection?.provider ?? run.ai.provider,
      classification_model: ai?.selection?.classificationModel ?? run.ai.classificationModel ?? null,
      review_model: ai?.selection?.reviewModel ?? run.ai.reviewModel ?? null,
      base_sha: ai?.baseSha ?? null, head_sha: ai?.headSha ?? null,
      category: ai?.classification?.category ?? null, classification_confidence: ai?.classification?.confidence ?? null,
      technologies: ai?.technologies?.join('; ') ?? null,
      additions: changed?.additions ?? null, deletions: changed?.deletions ?? null, churn,
      changed_files: changed?.changedFileCount ?? null, commits: changed?.commitCount ?? null,
      findings: entry?.review ? findings.length : null,
      critical: entry?.review ? findings.filter(f => f.severity.toLowerCase() === 'critical').length : null,
      high: entry?.review ? findings.filter(f => f.severity.toLowerCase() === 'high').length : null,
      findings_per_1000_changed_lines: churn != null ? ratio(findings.length * 1000, churn) : null,
      execution_status: ai?.execution?.status ?? null, limitation_count: ai?.limitations.length ?? null,
      duration_ms: entry?.durationMs ?? null, input_tokens: sumKnown(usage.map(u => u.inputTokens)),
      output_tokens: sumKnown(usage.map(u => u.outputTokens)), estimated_cost_usd: sumKnown(usage.map(u => u.estimatedCost)),
      error: entry?.error ?? review?.error ?? null, summary: review?.summary ?? null,
      protocol_version: ai?.efficiency?.protocolVersion ?? (ai ? 'legacy-v2' : null), protocol_hash: ai?.efficiency?.protocolHash ?? null,
      reviewable_files: ai?.efficiency?.reviewableFiles ?? null, excluded_files: ai?.efficiency?.excludedFiles ?? null,
      planned_blocks: ai?.efficiency?.plannedBlocks ?? null, completed_blocks: ai?.efficiency?.completedBlocks ?? null,
      reused_blocks: ai?.efficiency?.reusedBlocks ?? null,
      response_cache_hits: ai?.efficiency?.responseCacheHits ?? null, token_count_cache_hits: ai?.efficiency?.tokenCountCacheHits ?? null,
      human_verdict: null, human_reviewer_id: null, human_notes: null,
    }
  })
  const merged = prs.filter(p => p.merged)
  const mergedAttempted = merged.filter(p => p.verdict !== 'pending')
  const critical = merged.filter(p => p.verdict === 'critical').length
  const correct = merged.filter(p => p.verdict === 'correct').length
  const blocked = merged.filter(p => p.verdict === 'blocked').length
  const completed = prs.filter(p => p.review_status === 'Completed').length
  const completedRows = prs.filter(p => p.review_status === 'Completed')
  const knownChurn = completedRows.filter(p => typeof p.churn === 'number')
  const totalChurn = knownChurn.reduce((n, p) => n + (p.churn as number), 0)
  const findingsWithChurn = knownChurn.reduce((n, p) => n + (p.findings as number), 0)
  const durations = entries.flatMap(e => e.durationMs == null ? [] : [e.durationMs]).sort((a, b) => a - b)
  const medianDuration = durations.length ? (durations[Math.floor((durations.length - 1) / 2)]! + durations[Math.floor(durations.length / 2)]!) / 2 : null
  const metrics: Row[] = [
    ['prs_listed', run.listed ? prs.length : null, null, null],
    ['prs_attempted', entries.length, null, null],
    ['prs_completed', completed, null, null],
    ['prs_pending', prs.filter(p => p.verdict === 'pending').length, null, null],
    ['review_completion_rate', ratio(completed, prs.length), completed, prs.length],
    ['merged_prs', merged.length, null, null],
    ['merged_prs_attempted', mergedAttempted.length, null, null],
    ['merged_critical', critical, null, null],
    ['merged_other_blockers', blocked, null, null],
    ['merged_correct', correct, null, null],
    ['merged_uncertain', merged.filter(p => p.verdict === 'uncertain').length, null, null],
    ['critical_rate_among_attempted_merges', ratio(critical, mergedAttempted.length), critical, mergedAttempted.length],
    ['blocking_rate_among_attempted_merges', ratio(critical + blocked, mergedAttempted.length), critical + blocked, mergedAttempted.length],
    ['correct_rate_among_attempted_merges', ratio(correct, mergedAttempted.length), correct, mergedAttempted.length],
    ['merged_attempt_coverage', ratio(mergedAttempted.length, merged.length), mergedAttempted.length, merged.length],
    ['completed_findings', completedRows.reduce((n, p) => n + (p.findings as number), 0), null, null],
    ['completed_prs_with_known_churn', knownChurn.length, null, null],
    ['findings_per_1000_changed_lines_completed', ratio(findingsWithChurn * 1000, totalChurn), findingsWithChurn * 1000, totalChurn],
    ['median_attempt_duration_ms', medianDuration, null, null],
    ['prs_with_known_cost', prs.filter(p => p.estimated_cost_usd != null).length, null, null],
    ['total_reported_cost_usd', sumKnown(prs.filter(p => p.verdict !== 'pending').map(p => p.estimated_cost_usd as number | null)), null, null],
  ].map(([metric, value, numerator, denominator]) => ({ ...common, metric: metric as string, value: value as Cell, numerator: numerator as Cell, denominator: denominator as Cell }))
  const findings: Row[] = [], usage: Row[] = [], limitations: Row[] = [], skills: Row[] = []
  for (const e of includeDetails ? entries : []) {
    const id = { ...common, pr_number: e.pull.number, review_id: e.review?.id ?? null }
    uniqueFindings(e.review).forEach((f, index) => findings.push({ ...id, finding_id: `${run.id}:${e.pull.number}:${index + 1}`,
      category: f.category, severity: f.severity, confidence: f.confidence, file: f.filePath, line: f.line, message: f.message,
      human_valid: null, human_reviewer_id: null, human_notes: null }))
    e.review?.ai?.usage.forEach(u => usage.push({ ...id, stage: u.stage, provider: u.provider, model: u.model,
      input_tokens: u.inputTokens, cached_input_tokens: u.cachedInputTokens, output_tokens: u.outputTokens,
      estimated_cost_usd: u.estimatedCost, duration_ms: u.durationMs,
      input_characters: u.inputCharacters ?? null, request_bytes: u.requestBytes ?? null, reserved_input_tokens: u.reservedInputTokens ?? null }))
    e.review?.ai?.limitations.forEach(message => limitations.push({ ...id, scope: 'review', message }))
    e.review?.ai?.specialists.forEach(s => s.limitations.forEach(message => limitations.push({ ...id, scope: s.specialist, message })))
    e.review?.ai?.skills.forEach(s => skills.push({ ...id, skill_id: s.id, version: s.version, hash: s.hash }))
  }
  return { prs, metrics, findings, usage, limitations, skills }
}

export async function saveAudit(run: AuditRun, entries: AuditEntry[], changed?: AuditEntry, statusOnly = false) {
  const tables = changed ? auditTables({ ...run, cohort: [changed.pull] }, [changed]) : auditTables(run, entries, !statusOnly)
  if (statusOnly && !changed) tables.prs = []
  if (changed) tables.metrics = auditTables(run, entries, false).metrics
  const response = await fetch('/api/audits', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, signal: AbortSignal.timeout(30000),
    body: JSON.stringify({ runId: run.id, tables: {
      runs: [{ schema_version: '1.0', run_id: run.id, repository: run.repository,
        started_at_utc: run.startedAt, finished_at_utc: run.finishedAt ?? null, status: run.status,
        cohort_listing_complete: run.listed, provider: run.ai.provider,
        classification_model: run.ai.classificationModel ?? null, review_model: run.ai.reviewModel ?? null }],
      ...tables,
    } }),
  })
  const result = await response.json().catch(() => null)
  if (!response.ok || result?.saved !== true || result?.runId !== run.id)
    throw new Error(result?.detail || 'No se pudo guardar la auditoría en SQL Server.')
}
