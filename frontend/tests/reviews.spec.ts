import { expect, test, type Route } from '@playwright/test'
import { auditVerdict } from '../src/mergeAudit'
import type { PullRequestSummary, Review } from '../src/api'
import { auditTables, type AuditRun } from '../src/auditExport'

test('SQL audit tables preserve missing data, deduplicate evidence and keep literal text', async () => {
  const merged = { ...pull, mergedAt: '2026-09-22T00:00:00Z', title: '=1+1' }
  const run: AuditRun = { id: 'run-test', repository: 'https://github.com/org/repo', startedAt: '2026-11-08T00:00:00Z',
    status: 'cancelled', listed: true, ai: { provider: 'OpenAI' }, cohort: [merged, { ...merged, number: 33 }] }
  const finding = { category: 'security', severity: 'critical', filePath: 'x.ts', line: 1, message: '=HYPERLINK("x")', confidence: 0.9 }
  const review = { id: 'r1', status: 'Failed', findings: [finding], ai: {
    specialists: [{ specialist: 'general', findings: [finding], limitations: [] }], limitations: ['Missing context'],
    skills: [{ id: 'core', version: '1', hash: 'abc' }], usage: [{ stage: 'general', model: 'm', provider: 'OpenAI',
      inputTokens: 20, outputTokens: null, estimatedCost: null, cachedInputTokens: null, durationMs: 100 }],
  } } as unknown as Review
  const entries = [{ pull: merged, review }]
  const tables = auditTables(run, entries)
  expect(tables.findings).toHaveLength(1)
  expect(tables.prs[1]).toMatchObject({ verdict: 'pending', findings: null })
  expect(tables.prs[0]).toMatchObject({ estimated_cost_usd: null, output_tokens: null, input_tokens: 20 })
  expect(tables.metrics.find(m => m.metric === 'critical_rate_among_attempted_merges')).toMatchObject({ value: 1, numerator: 1, denominator: 1 })
  expect(tables.prs[0]?.title).toBe('=1+1')
  expect(tables.findings[0]?.message).toBe('=HYPERLINK("x")')
  expect(JSON.stringify(tables)).not.toContain('apiKey')
  const empty = auditTables({ ...run, cohort: [] }, [])
  expect(empty.metrics.find(m => m.metric === 'review_completion_rate')?.value).toBeNull()
})

test('merge verdicts preserve critical findings and never approve incomplete evidence', () => {
  const merged = { mergedAt: '2026-09-22T00:00:00Z' } as PullRequestSummary
  const approved = { status: 'Completed', findings: [], ai: { recommendation: 'Approve', limitations: [], execution: { status: 'Passed' }, specialists: [] } } as unknown as Review
  expect(auditVerdict({ pull: merged, review: approved })).toBe('correct')
  expect(auditVerdict({ pull: merged, review: { ...approved, status: 'Failed' } })).toBe('uncertain')
  expect(auditVerdict({ pull: merged, error: 'Disconnected' })).toBe('uncertain')
  expect(auditVerdict({ pull: merged, review: { ...approved, ai: { ...approved.ai!, limitations: ['Missing source'] } } })).toBe('uncertain')
  const critical = { category: 'security', message: 'Injection', filePath: 'a.ts', line: 1, severity: 'critical', confidence: 1 }
  expect(auditVerdict({ pull: merged, review: { ...approved, status: 'Failed', findings: [critical] } })).toBe('critical')
  expect(auditVerdict({ pull: merged, review: { ...approved, findings: [{ ...critical, severity: 'high' }] } })).toBe('blocked')
  expect(auditVerdict({ pull: { ...merged, mergedAt: null }, review: approved })).toBe('unmerged')
})

test('audits all states, continues after errors and groups merge outcomes', async ({ page }) => {
  const checkpoints: any[] = []
  await page.route('**/api/audits', route => {
    const saved = route.request().postDataJSON()
    checkpoints.push(saved)
    return route.fulfill({ json: { runId: saved.runId, saved: true } })
  })
  const items = [1, 2, 3, 4, 5].map(number => ({ ...pull, number, title: `Audit PR ${number}`, state: number === 5 ? 'open' : 'closed', mergedAt: number === 5 ? null : '2026-09-22T00:00:00Z' }))
  const requested: number[] = []
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: route.request().postDataJSON().mergedOnly ? items : [items[4]] }))
  await page.route('**/api/reviews/stream', async route => {
    const number = route.request().postDataJSON().pullRequestNumber
    requested.push(number)
    if (number === 3) { await route.fulfill({ status: 502, json: { detail: 'Unavailable' } }); return }
    await streamReply(route, { status: 'Completed', summary: 'Reviewed', findings: number === 2 ? [{ severity: 'critical', message: 'SQL injection', filePath: 'query.ts', line: 3 }] : [],
      ai: { recommendation: 'Approve', limitations: [], execution: { status: 'Passed', reason: 'Tests passed', steps: [] }, specialists: [], skills: [], usage: [] } })
  })
  await page.goto('/')
  await page.getByRole('combobox', { name: /^Estado/ }).selectOption('open')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: 'Analizar PR fusionados', exact: true }).click()
  const audit = page.getByRole('region', { name: 'Auditoría de merges' })
  await expect(audit).toContainText('Análisis finalizado.')
  expect(requested).toEqual([1, 2, 3, 4])
  await expect(audit).toContainText('Merge correcto según el análisis (2)')
  await expect(audit).toContainText('No debía mergearse: errores críticos (1)')
  await expect(audit).toContainText('Requiere revisión humana (1)')
  await expect(audit).not.toContainText('Sin merge')
  await audit.locator('summary').filter({ hasText: '#2 ·' }).click()
  await expect(audit).toContainText('SQL injection')
  await expect.poll(() => checkpoints.at(-1)?.tables.runs[0].status).toBe('completed')
  await expect(audit.getByRole('button', { name: /Guardar|Exportar/ })).toHaveCount(0)
  const saved = checkpoints.at(-1)
  expect(checkpoints.filter(c => c.tables.runs[0].status === 'running')).toHaveLength(6)
  expect(checkpoints[1].tables.prs.every((pr: any) => pr.verdict === 'pending')).toBe(true)
  expect(checkpoints[2].tables.prs[0].review_status).toBe('Completed')
  expect(checkpoints[1].tables.prs).toHaveLength(4)
  expect(checkpoints.slice(2).every(c => c.tables.prs.length === 1)).toBe(true)
  expect(saved.tables.prs).toHaveLength(1)
  expect(saved.tables.runs[0].status).toBe('completed')
  expect(Object.keys(saved.tables).sort()).toEqual(['findings', 'limitations', 'metrics', 'prs', 'runs', 'skills', 'usage'])

})

test('cancelling an audit leaves pending PRs unclassified', async ({ page }) => {
  const checkpoints: any[] = []
  await page.route('**/api/audits', route => {
    const saved = route.request().postDataJSON()
    checkpoints.push(saved)
    return route.fulfill({ json: { runId: saved.runId, saved: true } })
  })
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull, { ...pull, number: 33 }] }))
  await page.route('**/api/reviews/stream', route => route.fulfill({ contentType: 'application/x-ndjson', body: '' }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.route('**/api/reviews/stream', async route => { await new Promise(resolve => setTimeout(resolve, 1500)); await streamReply(route, { status: 'Completed', findings: [] }) })
  await page.getByRole('button', { name: 'Analizar PR fusionados', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Cancelar auditoría' })).toBeVisible()
  await page.getByRole('button', { name: 'Cancelar auditoría' }).click()
  const audit = page.getByRole('region', { name: 'Auditoría de merges' })
  await expect(audit).toContainText('Análisis cancelado. El resumen es parcial.')
  await expect(audit).toContainText('Pendientes: 2')
  await expect(audit.locator('details')).toHaveCount(0)
  await expect.poll(() => checkpoints.at(-1)?.tables.runs[0].status).toBe('cancelled')
  await expect(audit.getByRole('button', { name: /Guardar|Exportar/ })).toHaveCount(0)
  const saved = checkpoints.at(-1)
  expect(saved.tables.runs[0].status).toBe('cancelled')
  expect(saved.tables.prs.every((pr: any) => pr.verdict === 'pending')).toBe(true)

})

test('completed PRs are excluded before streaming and failed PRs can be retried', async ({ page }) => {
  const requested: number[] = []
  const items = [pull, { ...pull, number: 33 }]
  await page.route('**/api/reviews/completed', route => route.fulfill({ json: [pull.number] }))
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: items }))
  await page.route('**/api/reviews/stream', async route => {
    requested.push(route.request().postDataJSON().pullRequestNumber)
    await streamReply(route, { status: 'Completed', findings: [] })
  })
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: 'Analizar PR fusionados', exact: true }).click()
  await expect.poll(() => requested.length).toBe(1)
  expect(requested).toEqual([33])
  await expect(page.getByText('Omitidos por estar completados: 1.', { exact: false })).toBeVisible()
})

const catalog = {
  defaultProvider: 'OpenAI',
  providers: ['OpenAI', 'Gemini', 'DeepSeek'].map(provider => ({
    provider, hasServerCredentials: true, classificationModel: `${provider}-classify`, reviewModel: `${provider}-review`,
    models: [{ id: `${provider}-classify`, classification: true, review: false, tools: false }, { id: `${provider}-review`, classification: false, review: true, tools: true }],
  })),
}
test.beforeEach(async ({ page }) => {
  await page.route('**/api/reviews/completed', route => route.fulfill({ json: [] }))
  await page.route('**/api/audits', route => route.fulfill({ json: { runId: route.request().postDataJSON().runId, saved: true } }))
  await page.route('**/api/ai/models', route => route.fulfill({ json: catalog }))
})

test('sends an AI key per review, clears it when switching providers and never persists it', async ({ page }) => {
  await page.route('**/api/ai/models', route => route.fulfill({ json: {
    ...catalog, providers: catalog.providers.map(p => ({ ...p, hasServerCredentials: false })),
  } }))
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull] }))
  await page.route('**/api/reviews/stream', async route => {
    expect(route.request().postDataJSON()).toMatchObject({
      aiApiKey: 'gemini-session-key', ai: { provider: 'Gemini', classificationModel: 'Gemini-classify', reviewModel: 'Gemini-review' },
    })
    await streamReply(route, { id: 'review-id', status: 'Completed', summary: 'Listo', findings: [], pullRequest: null })
  })
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: /Mejorar navegación/ }).click()
  await expect(page.getByRole('button', { name: 'Consultar revisión' })).toBeDisabled()
  const key = page.getByLabel('Clave de API de IA')
  await expect(key).toHaveAttribute('type', 'password')
  await key.fill('openai-session-key')
  await expect(page.getByRole('button', { name: 'Consultar revisión' })).toBeEnabled()
  await page.getByLabel('Proveedor de IA').selectOption('Gemini')
  await expect(key).toHaveValue('')
  await expect(page.getByRole('button', { name: 'Consultar revisión' })).toBeDisabled()
  await key.fill('gemini-session-key')
  await page.getByRole('button', { name: 'Consultar revisión' }).click()
  await expect(page.getByText('Consulta completada', { exact: true })).toBeVisible()
  expect(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage]))).not.toContain('session-key')
  await page.reload()
  await expect(page.getByLabel('Clave de API de IA')).toHaveValue('')
})
const streamReply = (route: Route, review: unknown) => route.fulfill({
  contentType: 'application/x-ndjson', body: [
    { type: 'started', reviewId: 'review-id', stage: 'starting', message: 'Iniciando revisión.' },
    { type: 'progress', reviewId: 'review-id', stage: 'classification', message: 'Clasificando cambios.' },
    { type: 'result', reviewId: 'review-id', stage: 'finished', message: 'Resultado final.', review },
  ].map(event => JSON.stringify(event)).join('\n') + '\n',
})

const pull = { number: 32, title: 'Mejorar navegación', description: '<script>alert(1)</script>', state: 'closed', isDraft: false, author: 'ucr-labs', webUrl: 'https://github.com/UCR-Labs/Coope-Web/pull/32', baseReference: 'main', headReference: 'feature/nav', createdAt: '2026-09-01T00:00:00Z', updatedAt: '2026-09-22T00:00:00Z', closedAt: '2026-09-22T00:00:00Z', mergedAt: '2026-09-22T00:00:00Z' }

test('status cards filter open, merged and all PRs together with search', async ({ page }) => {
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [
    { ...pull, state: 'open', mergedAt: null, closedAt: null },
    { ...pull, number: 33, title: 'Closed PR', state: 'closed', mergedAt: null },
    { ...pull, number: 34, title: 'Merged PR', state: 'closed', mergedAt: '2026-09-22T00:00:00Z' },
    { ...pull, number: 35, title: 'Draft PR', isDraft: true, state: 'open', mergedAt: null },
  ] }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await expect(page.locator('.pull-row')).toHaveCount(4)
  await page.getByRole('button', { name: /Closed PR/ }).click()
  await page.getByRole('button', { name: /^Abiertos/ }).click()
  await expect(page.getByRole('button', { name: /^Abiertos/ })).toHaveAttribute('aria-pressed', 'true')
  await expect(page.locator('.pull-row')).toHaveCount(2)
  await expect(page.locator('.pull-list')).not.toContainText('Closed PR')
  await expect(page.locator('.pull-list')).not.toContainText('Merged PR')
  await expect(page.locator('.detail-title')).toHaveCount(0)
  await page.getByLabel('Buscar pull requests').fill('35')
  await expect(page.locator('.pull-row')).toHaveCount(1)
  await expect(page.locator('.pull-row')).toContainText('Draft PR')
  await page.getByLabel('Buscar pull requests').fill('')
  await page.getByRole('button', { name: /^Integrados/ }).click()
  await expect(page.locator('.pull-row')).toHaveCount(1)
  await expect(page.locator('.pull-row')).toContainText('Merged PR')
  await page.getByRole('button', { name: /^Pull requests 4/ }).click()
  await expect(page.locator('.pull-row')).toHaveCount(4)
})

test('connects, filters, reviews files and keeps credentials out of storage', async ({ page }) => {
  await page.route('**/api/pull-requests/list', async route => {
    expect(route.request().postDataJSON()).toEqual({ location: 'https://github.com/UCR-Labs/Coope-Web', state: 'all', gitHubToken: 'test-token', mergedOnly: false })
    await route.fulfill({ json: [pull, { ...pull, number: 33, title: 'Actualizar estilos' }] })
  })
  await page.route('**/api/reviews/stream', async route => {
    expect(route.request().postDataJSON()).toMatchObject({ provider: 'GitHub', pullRequestNumber: 32, gitHubToken: 'test-token', location: 'https://github.com/UCR-Labs/Coope-Web' })
    await streamReply(route, { id: 'review-id', status: 'Completed', summary: 'Retrieved GitHub pull request #32.', error: null, findings: [], pullRequest: { ...pull, changedFileCount: 1, additions: 2, deletions: 1, commitCount: 1, files: [{ path: 'src/nav.vue', additions: 2, deletions: 1, patch: '@@ -1 +1 @@\n-old\n+new' }] } })
  })
  await page.goto('/')
  await page.getByLabel('Token de acceso').fill('test-token')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByLabel('Buscar pull requests').fill('32')
  await expect(page.getByRole('button', { name: /Actualizar estilos/ })).toHaveCount(0)
  await page.getByRole('button', { name: /Mejorar navegación/ }).click()
  await expect(page.locator('.description')).toHaveText('<script>alert(1)</script>')
  // Editing the connection form must not change the repository for the loaded PR.
  await page.getByLabel('Repositorio de GitHub').fill('https://github.com/another/repo')
  await page.getByRole('button', { name: 'Consultar revisión' }).click()
  await expect(page.getByText('Consulta completada', { exact: true })).toBeVisible()
  await page.locator('summary').click()
  await expect(page.locator('pre')).toContainText('+new')
  expect(await page.evaluate(() => `${JSON.stringify(localStorage)} ${JSON.stringify(sessionStorage)}`)).not.toContain('test-token')
})

test('handles validation, failed reviews and backend errors', async ({ page }) => {
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull] }))
  await page.route('**/api/reviews/stream', route => streamReply(route, { status: 'Failed', error: 'GitHub denied access.', findings: [], pullRequest: null }))
  await page.goto('/')
  await page.getByLabel('Repositorio de GitHub').fill('https://example.com/repo/test')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await expect(page.getByRole('alert')).toContainText('Ingresa la URL')
  await page.getByLabel('Repositorio de GitHub').fill('https://github.com/UCR-Labs/Coope-Web')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: /Mejorar navegación/ }).click()
  await page.getByRole('button', { name: 'Consultar revisión' }).click()
  await expect(page.getByRole('alert')).toHaveText('GitHub denied access.')
  await page.route('**/api/pull-requests/list', route => route.fulfill({ status: 502, json: { detail: 'GitHub unavailable.' } }))
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await expect(page.getByRole('alert')).toHaveText('GitHub unavailable.')
  await expect(page.getByText('Consulta completada', { exact: true })).toHaveCount(0)
})

test('empty results and mobile layout', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 })
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [] }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await expect(page.getByText('Sin resultados', { exact: true })).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true)
})

test('provider selection resets models and renders partial AI evidence', async ({ page }) => {
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull] }))
  await page.route('**/api/reviews/stream', async route => {
    expect(route.request().postDataJSON().ai).toEqual({ provider: 'Gemini', classificationModel: 'Gemini-classify', reviewModel: 'Gemini-review' })
    await streamReply(route, { id: 'review-id', status: 'Failed', error: 'Un especialista no completó la revisión.', findings: [], pullRequest: null,
      ai: { selection: route.request().postDataJSON().ai, classification: { category: 'fix', rationale: 'Corrige navegación', scope: 'Menú', evidence: ['src/nav.vue'], confidence: 0.9 }, technologies: ['vue-typescript'], skills: [{ id: 'vue-typescript', version: '1.0.0', hash: 'abc' }], specialists: [], execution: { status: 'Skipped', reason: 'Runner no configurado.', steps: [] }, limitations: ['Presupuesto agotado.'], recommendation: 'NeedsHumanReview', headSha: 'abc', baseSha: 'def', usage: [{ stage: 'classification', provider: 'Gemini', model: 'Gemini-classify', inputTokens: 100, cachedInputTokens: null, outputTokens: 20, estimatedCost: null, durationMs: 10 }] } })
  })
  await page.goto('/')
  await expect(page.getByLabel('Proveedor de IA')).toHaveValue('OpenAI')
  await page.getByLabel('Proveedor de IA').selectOption('DeepSeek')
  await expect(page.getByLabel('Modelo de clasificación')).toHaveValue('DeepSeek-classify')
  await page.getByLabel('Proveedor de IA').selectOption('Gemini')
  await expect(page.getByLabel('Modelo de revisión')).toHaveValue('Gemini-review')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: /Mejorar navegación/ }).click()
  await page.getByRole('button', { name: 'Consultar revisión' }).click()
  await expect(page.getByText('Clasificando cambios.')).toBeVisible()
  await expect(page.getByText('Requiere revisión humana', { exact: true })).toBeVisible()
  await expect(page.getByText('Corrige navegación', { exact: true })).toBeVisible()
  await expect(page.getByText('Presupuesto agotado.', { exact: true })).toBeVisible()
  await expect(page.locator('.usage-table')).toContainText('N/D')
})

test('unconfigured AI disables review without hiding repository browsing', async ({ page }) => {
  await page.route('**/api/ai/models', route => route.fulfill({ json: { defaultProvider: 'OpenAI', providers: [] } }))
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull] }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: /Mejorar navegación/ }).click()
  await expect(page.getByRole('button', { name: 'Consultar revisión' })).toBeDisabled()
  await expect(page.getByText(/No hay modelos disponibles/)).toBeVisible()
})

test('truncated stream is never shown as a completed review', async ({ page }) => {
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull] }))
  await page.route('**/api/reviews/stream', route => route.fulfill({ contentType: 'application/x-ndjson', body: JSON.stringify({ type: 'started', reviewId: 'id', stage: 'starting', message: 'Iniciando revisión.' }) + '\n' }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: /Mejorar navegación/ }).click()
  await page.getByRole('button', { name: 'Consultar revisión' }).click()
  await expect(page.getByRole('alert')).toContainText('Se interrumpió la conexión')
  await expect(page.getByText('Consulta completada', { exact: true })).toHaveCount(0)
})

for (const includeResultEvent of [true, false]) {
  test(`reads a durable result by pages after ${includeResultEvent ? 'a compact result event' : 'a disconnected stream'}`, async ({ page }) => {
    const id = '12345678-1234-1234-1234-123456789abc'
    let analysisCalls = 0
    const offsets: number[] = []
    const files = Array.from({ length: 26 }, (_, i) => ({ path: `file-${i}.ts`, status: 'modified', additions: 1, deletions: 0, changes: 1, previousPath: null, patch: '+saved' }))
    await page.route('**/api/pull-requests/list', route => route.fulfill({ json: [pull] }))
    await page.route('**/api/reviews/stream', route => {
      analysisCalls++
      const events = [{ type: 'started', reviewId: id, stage: 'starting', message: 'Processing' }]
      if (includeResultEvent) events.push({ type: 'result', reviewId: id, stage: 'finished', message: 'Saved' })
      return route.fulfill({ contentType: 'application/x-ndjson', body: events.map(e => JSON.stringify(e)).join('\n') + '\n' })
    })
    await page.route(`**/api/reviews/${id}/summary`, route => route.fulfill({ json: {
      review: { id, status: 'Completed', summary: 'Recovered without repeated AI', error: null, findings: [], pullRequest: { ...pull, files: [], changedFileCount: files.length, commitCount: 1, additions: 26, deletions: 0 } },
      counts: { files: files.length, findings: 0, usage: 0, limitations: 0, specialists: 0 },
    } }))
    await page.route(`**/api/reviews/${id}/data/files?*`, route => {
      const offset = Number(new URL(route.request().url()).searchParams.get('offset'))
      offsets.push(offset)
      const items = files.slice(offset, offset + 25)
      return route.fulfill({ json: { items, offset, nextOffset: offset + items.length } })
    })
    await page.goto('/')
    await page.getByRole('button', { name: 'Cargar pull requests' }).click()
    await page.getByRole('button', { name: /Mejorar navegaci/ }).click()
    await page.getByRole('button', { name: /Consultar revisi/ }).click()
    await expect(page.getByText('Recovered without repeated AI')).toBeVisible()
    expect(analysisCalls).toBe(1)
    expect(offsets).toEqual([0, 25])
  })
}

test('batch reads only paper results and sends incremental checkpoints without downloading patches', async ({ page }) => {
  const checkpoints: any[] = []
  let fileRequests = 0
  const items = [pull, { ...pull, number: 33 }]
  const reviews = new Map<string, number>()
  await page.route('**/api/audits', route => {
    const body = route.request().postDataJSON(); checkpoints.push(body)
    return route.fulfill({ json: { runId: body.runId, saved: true } })
  })
  await page.route('**/api/pull-requests/list', route => route.fulfill({ json: items }))
  await page.route('**/api/reviews/stream', route => {
    const number = route.request().postDataJSON().pullRequestNumber
    const id = `00000000-0000-0000-0000-${String(number).padStart(12, '0')}`
    reviews.set(id, number)
    return route.fulfill({ contentType: 'application/x-ndjson', body: JSON.stringify({ type: 'result', reviewId: id, stage: 'finished', message: 'Saved' }) + '\n' })
  })
  await page.route('**/api/reviews/*/summary', route => {
    const id = new URL(route.request().url()).pathname.split('/')[3]!
    return route.fulfill({ json: { review: { id, status: 'Completed', summary: 'Saved paper result', findings: [], error: null, pullRequest: { ...pull, number: reviews.get(id), files: [], changedFileCount: 10000, additions: 1, deletions: 0, commitCount: 1 } }, counts: { files: 10000, findings: 0 } } })
  })
  await page.route('**/api/reviews/*/data/files?*', route => { fileRequests++; return route.fulfill({ json: { items: [], nextOffset: 0 } }) })
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: 'Analizar PR fusionados', exact: true }).click()
  await expect.poll(() => checkpoints.at(-1)?.tables.runs[0].status).toBe('completed')
  expect(fileRequests).toBe(0)
  expect(checkpoints[1].tables.prs).toHaveLength(2)
  expect(checkpoints.slice(2).every(c => c.tables.prs.length === 1)).toBe(true)
})

test('unmerged PRs are not reviewed individually or in the merged study batch', async ({ page }) => {
  const requested: number[] = []
  const discarded = { ...pull, number: 178, title: 'Closed without merge', mergedAt: null, state: 'closed' }
  const merged = { ...pull, number: 179, title: 'Included merged PR' }
  let mergedOnly = false
  await page.route('**/api/pull-requests/list', route => {
    if (route.request().postDataJSON().mergedOnly) mergedOnly = true
    // Include an ineligible row deliberately: the frontend must filter defensively.
    return route.fulfill({ json: [discarded, merged] })
  })
  await page.route('**/api/reviews/stream', async route => {
    requested.push(route.request().postDataJSON().pullRequestNumber)
    await streamReply(route, { status: 'Completed', summary: 'Merged only', findings: [] })
  })
  await page.goto('/')
  await page.getByRole('button', { name: 'Cargar pull requests' }).click()
  await page.getByRole('button', { name: /Closed without merge/ }).click()
  await expect(page.getByRole('button', { name: 'Consultar revisi\u00f3n' })).toBeDisabled()
  await page.getByRole('button', { name: 'Analizar PR fusionados', exact: true }).click()
  await expect.poll(() => requested.length).toBe(1)
  expect(requested).toEqual([179])
  expect(mergedOnly).toBe(true)
})
