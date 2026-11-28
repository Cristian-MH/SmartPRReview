import type { PullRequestSummary, Review } from './api'

export type AuditVerdict = 'correct' | 'critical' | 'blocked' | 'uncertain' | 'unmerged'
export interface AuditEntry { pull: PullRequestSummary; review?: Review; error?: string; durationMs?: number }
export const auditLabels: Record<AuditVerdict, string> = {
  correct: 'Merge correcto según el análisis',
  critical: 'No debía mergearse: errores críticos',
  blocked: 'Merge con otros bloqueos',
  uncertain: 'Requiere revisión humana',
  unmerged: 'Sin merge',
}
export function auditVerdict(entry: AuditEntry): AuditVerdict {
  if (!entry.pull.mergedAt) return 'unmerged'
  const review = entry.review
  const findings = [...(review?.findings ?? []), ...(review?.ai?.specialists.flatMap(s => s.findings) ?? [])]
  if (findings.some(f => f.severity.toLowerCase() === 'critical')) return 'critical'
  if (findings.some(f => f.severity.toLowerCase() === 'high') || review?.ai?.recommendation === 'RequestChanges') return 'blocked'
  if (entry.error || review?.status !== 'Completed' || !review.ai || review.ai.recommendation !== 'Approve' ||
    review.ai.limitations.length || review.ai.execution?.status !== 'Passed') return 'uncertain'
  return 'correct'
}
