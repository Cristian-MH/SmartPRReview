using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Application.Reviews;
using SmartPRReview.Domain.Reviews;

namespace SmartPRReview.Application.AI;

public sealed class ReviewPipeline(IAiRegistry registry, IPullRequestContextProvider contexts, ISkillCatalog skills,
    IExecutionRunner runner, IModelInputFormatter formatter, ReviewLimits limits, IReviewStore store, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<Review> RunAsync(Review review, ResolvedAi selected, string? token, ProgressSink? progress, CancellationToken ct)
    {
        var report = review.Ai?.Selection == selected.Selection ? review.Ai : new AiReview { Selection = selected.Selection };
        var checkpoint = review.Checkpoint ?? new ReviewCheckpoint();
        if (checkpoint.DefinitionHash.Length == 0)
        {
            if (limits.DiffContextLines is < 0 or > 20 || limits.ClassificationFiles is < 1 or > 50 ||
                limits.ClassificationPatchFiles is < 1 or > 12 || limits.ClassificationCharacters is < 100 or > 4000 ||
                limits.PackInputFraction is < 0.5m or > 0.95m)
                throw new AiConfigurationException("Configuración de optimización fuera de los rangos permitidos.", 400);
            checkpoint.Optimization ??= new(limits.DiffContextLines, limits.ClassificationFiles, limits.ClassificationPatchFiles,
                limits.ClassificationCharacters, limits.PackBlocks, limits.PackInputFraction);
        }
        report.Efficiency ??= new();
        review = review with { Ai = report, Checkpoint = checkpoint, Status = ReviewStatus.Processing, Error = null };
        async Task Save(CancellationToken cancellation)
        {
            review = review with { UpdatedAt = clock.GetUtcNow() };
            await store.SetAsync(review, cancellation);
        }
        async Task Stage(string stage, string message)
        {
            await Save(ct);
            if (progress is not null) await progress(new("progress", review.Id, stage, message), ct);
        }
        try
        {
            await Stage("context", "Recuperando el contexto persistido del PR.");
            ReviewContext context;
            if (checkpoint.DefinitionHash.Length > 0 && review.PullRequest is { } snapshot)
            {
                context = new(snapshot);
                context.Sources.AddRange(checkpoint.Sources.Select(s => new SourceFile(s.Path, s.Revision, s.Content)));
                context.Commits.AddRange(checkpoint.Commits); context.Limitations.AddRange(checkpoint.Limitations);
                context.Bytes = context.Sources.Sum(s => Encoding.UTF8.GetByteCount(s.Content));
            }
            else context = await contexts.CollectAsync(review.Repository, token, ct);
            if (!context.Snapshot.IsMerged) throw new ReviewNotMergedException();
            var classifier = skills.Get("classification"); var core = skills.Get("core-review");
            var applicable = skills.Select(context);
            var specialists = applicable.Take(limits.MaxSpecialists).ToArray();
            if (applicable.Count > specialists.Length) AddDistinct(report.Limitations, ["Se omitieron especialistas por el límite configurado; se requiere validación humana."]);
            var definition = ReviewWorkPlanner.Hash(JsonSerializer.Serialize(selected.Selection, Json) + classifier.Identity.Hash + core.Identity.Hash +
                string.Join(";", specialists.Select(s => s.Identity.Hash)) + context.Snapshot.BaseSha + context.Snapshot.HeadSha + limits.ChunkCharacters +
                (checkpoint.Optimization is null ? "/v2" : JsonSerializer.Serialize(checkpoint.Optimization, Json) + "/" + ReviewWorkPlanner.ProtocolVersion));
            if (checkpoint.DefinitionHash != "" && checkpoint.DefinitionHash != definition ||
                report.BaseSha is not null && (report.BaseSha != context.Snapshot.BaseSha || report.HeadSha != context.Snapshot.HeadSha))
            {
                report = new AiReview { Selection = selected.Selection, Efficiency = new() };
                checkpoint = new ReviewCheckpoint { Optimization = checkpoint.Optimization };
            }
            report.Efficiency ??= new();
            report.Efficiency.ProtocolVersion = checkpoint.Optimization is null ? "legacy-v2" : ReviewWorkPlanner.ProtocolVersion;
            report.Efficiency.ProtocolHash = ReviewWorkPlanner.Hash(JsonSerializer.Serialize(new
            {
                report.Efficiency.ProtocolVersion, selected.Selection, catalog = skills.Identities, checkpoint.Optimization,
                limits.ClassificationInput, limits.ClassificationOutput, limits.SpecialistInput, limits.SpecialistOutput,
                limits.ChunkCharacters, limits.MaxCalls, limits.MaxInput, limits.MaxOutput, limits.MaxChunks, limits.MaxSpecialists,
                classifier = new { selected.Classifier.ReasoningEffort, selected.Classifier.TokenCounting, selected.Classifier.ContextTokens },
                reviewer = new { selected.Reviewer.ReasoningEffort, selected.Reviewer.TokenCounting, selected.Reviewer.ContextTokens }
            }, Json));
            checkpoint.DefinitionHash = definition;
            checkpoint.Sources = context.Sources.Select(s => new CheckpointSource(s.Path, s.Revision, s.Content)).ToArray();
            checkpoint.Commits = context.Commits.ToArray(); checkpoint.Limitations = context.Limitations.ToArray();
            report.BaseSha = context.Snapshot.BaseSha; report.HeadSha = context.Snapshot.HeadSha;
            report.Limitations.RemoveAll(s => s.Contains(": revisión incompleta (", StringComparison.Ordinal));
            AddDistinct(report.Limitations, context.Limitations);
            if (!selected.Classifier.Verified || !selected.Reviewer.Verified)
                AddDistinct(report.Limitations, ["Modelos sin evaluación de integración registrada; se requiere validación humana."]);
            foreach (var skill in new[] { classifier, core }.Concat(specialists)) if (!report.Skills.Contains(skill.Identity)) report.Skills.Add(skill.Identity);
            AddDistinct(report.Technologies, specialists.Select(s => s.Identity.Id));
            review = review with { Ai = report, Checkpoint = checkpoint, PullRequest = context.Snapshot };
            await Save(ct);
            var client = registry.Client(selected.Selection.Provider);
            if (report.Classification is null)
            {
                await Stage("classification", "Clasificando con metadatos y evidencia acotados.");
                report.Classification = await ClassifyAsync(context, classifier, client, selected.Classifier, report, checkpoint, Save, ct);
                await Save(ct);
            }
            await Stage("execution", report.Execution is null ? "Ejecutando comprobaciones autorizadas." : "Reutilizando las comprobaciones registradas.");
            report.Execution ??= await runner.ExecuteAsync(context, token, ct);
            if (report.Execution.Status != "Passed") AddDistinct(report.Limitations, [report.Execution.Reason]);
            await Save(ct);
            var tools = new ReviewContextTools(contexts);
            var required = new HashSet<string>(); var errors = new List<string>(); var processed = 0;
            var plans = new Dictionary<string, IReadOnlyList<ReviewWork>>();
            foreach (var specialist in specialists)
            {
                if (checkpoint.Plans.TryGetValue(specialist.Identity.Id, out var savedPlan))
                    plans[specialist.Identity.Id] = savedPlan.Select(w => new ReviewWork(w.Paths, w.Text)).ToArray();
                else
                {
                    var work = ReviewWorkPlanner.Build(context, specialist, specialists, limits.ChunkCharacters, checkpoint.Optimization);
                    if (checkpoint.Optimization?.PackBlocks == true)
                        work = await PackAsync(context, specialist, core, work, report, selected.Reviewer, client, checkpoint, ct);
                    plans[specialist.Identity.Id] = work;
                    if (checkpoint.Optimization is not null) checkpoint.Plans[specialist.Identity.Id] = work.Select(w => new CheckpointWork(w.Paths, w.Text)).ToArray();
                }
            }
            report.Efficiency.ReviewableFiles = plans.Values.SelectMany(p => p).SelectMany(w => w.Paths).Distinct(StringComparer.Ordinal).Count();
            report.Efficiency.ExcludedFiles = context.Snapshot.Files.Count - report.Efficiency.ReviewableFiles;
            report.Efficiency.PlannedBlocks = plans.Values.Sum(p => p.Count);
            await Save(ct);
            foreach (var specialist in specialists)
            {
                var planned = plans[specialist.Identity.Id];
                var queue = new Queue<ReviewWork>(planned);
                var legacy = report.Specialists.FirstOrDefault(s => s.Specialist == specialist.Identity.Id);
                if (checkpoint.Batches.Count == 0 && planned.Count == 1 && legacy is not null &&
                    !report.Limitations.Any(s => s.Contains($"Contexto de {specialist.Identity.Id} reducido", StringComparison.Ordinal)))
                    checkpoint.Batches[planned[0].Key(specialist.Identity.Id)] = legacy;
                while (queue.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var work = queue.Dequeue(); var key = work.Key(specialist.Identity.Id);
                    var request = BatchRequest(context, specialist, core, work, report, selected.Reviewer, checkpoint.Optimization);
                    if (!checkpoint.Batches.ContainsKey(key) && !await FitsAsync(client, selected.Reviewer, request, limits.SpecialistInput, checkpoint, report, ct))
                    {
                        if (work.Text.Length < 1000) throw new AiRequestException("Las instrucciones o el esquema exceden el contexto del modelo; revisa la configuración.");
                        var middle = work.Text.Length / 2;
                        report.Efficiency.PlannedBlocks++;
                        queue.Enqueue(work with { Text = work.Text[..middle] }); queue.Enqueue(work with { Text = work.Text[middle..] }); continue;
                    }
                    required.Add(key);
                    if (checkpoint.Batches.ContainsKey(key)) { report.Efficiency.ReusedBlocks++; continue; }
                    if (++processed > limits.MaxChunks) throw new AiRequestException("Límite de bloques por solicitud alcanzado; el avance quedó guardado para continuar sin repetir bloques.");
                    await Stage("specialist", $"Revisando {specialist.Identity.Id}, bloque {processed}. Los anteriores no se repiten.");
                    try
                    {
                        var budget = new ReviewBudget(limits);
                        var response = await InvokeAsync(client, selected.Reviewer, request, key, budget, report, checkpoint, Save, limits.SpecialistInput, ct);
                        if (response.ToolCalls.Length > 0)
                        {
                            if (response.ToolCalls.Length > 2 || response.ToolCalls.Select(t => t.Id).Distinct().Count() != response.ToolCalls.Length) throw new AiRequestException("El especialista excedió la ronda de herramientas permitida.");
                            var results = new List<AiToolResult>();
                            foreach (var call in response.ToolCalls) results.Add(await tools.ExecuteAsync(call, context, report.Execution, token, client, selected.Reviewer.Id, ct));
                            checkpoint.Sources = context.Sources.Select(s => new CheckpointSource(s.Path, s.Revision, s.Content)).ToArray();
                            checkpoint.Limitations = context.Limitations.ToArray();
                            await Save(CancellationToken.None);
                            request = request with { Previous = response, ToolResults = results, Tools = [] };
                            request = await FitContinuationAsync(client, selected.Reviewer, request, checkpoint, report, ct);
                            response = await InvokeAsync(client, selected.Reviewer, request, key + "/final", budget, report, checkpoint, Save, limits.SpecialistInput, ct);
                        }
                        JsonElement payload;
                        try { payload = Parse(response, ReviewSchemas.Specialist); }
                        catch (Exception e) when (e is AiRequestException or JsonException)
                        {
                            request = request with { Input = request.Input + "\nDevuelve JSON válido. Error: " + SafeError(e), Previous = null, ToolResults = null, Tools = [] };
                            response = await InvokeAsync(client, selected.Reviewer, request, key + "/repair", budget, report, checkpoint, Save, limits.SpecialistInput, ct);
                            payload = Parse(response, ReviewSchemas.Specialist);
                        }
                        var findings = payload.GetProperty("findings").Deserialize<ReviewFinding[]>(Json)!;
                        var limitations = payload.GetProperty("limitations").Deserialize<string[]>(Json)!.ToList();
                        var accepted = findings.Where(f => ValidFinding(f, context) && work.Paths.Contains(f.FilePath, StringComparer.Ordinal)).ToArray();
                        if (accepted.Length != findings.Length) limitations.Add("Se descartaron hallazgos sin evidencia válida de archivo/línea en este bloque.");
                        checkpoint.Batches[key] = new(specialist.Identity.Id, payload.GetProperty("summary").GetString()!, accepted, limitations.ToArray());
                        report.Efficiency.CompletedBlocks = checkpoint.Batches.Count;
                        RebuildSpecialists(report, checkpoint); await Save(CancellationToken.None);
                    }
                    catch (Exception e) when (e is AiRequestException or JsonException or InvalidOperationException or HttpRequestException)
                    { errors.Add($"{specialist.Identity.Id}: revisión incompleta ({SafeError(e)})."); }
                }
                if (planned.Count == 0 && !report.Specialists.Any(s => s.Specialist == specialist.Identity.Id))
                    report.Specialists.Add(new(specialist.Identity.Id, "Sin cambios de texto aplicables; las limitaciones requieren validación humana.", [], []));
            }
            AddDistinct(report.Limitations, context.Limitations); AddDistinct(report.Limitations, errors); RebuildSpecialists(report, checkpoint);
            report.Efficiency.CompletedBlocks = required.Count(checkpoint.Batches.ContainsKey);
            report.Efficiency.PlannedBlocks = required.Count;
            var all = report.Specialists.SelectMany(s => s.Findings).GroupBy(f => (f.FilePath, f.Line, f.Category, f.Message)).Select(g => g.OrderByDescending(f => f.Confidence).First()).ToArray();
            var complete = required.All(checkpoint.Batches.ContainsKey);
            report.Recommendation = all.Any(f => f.Severity is "critical" or "high") || report.Execution.Status == "Failed" ? "RequestChanges" :
                !complete || report.Classification.Category is null || report.Limitations.Count > 0 || report.Execution.Status != "Passed" ? "NeedsHumanReview" : "Approve";
            review = review.Complete($"Cambio {report.Classification.Category ?? "no concluyente"}: {report.Classification.Scope}. {all.Length} hallazgos; recomendación informativa: {report.Recommendation}.", context.Snapshot, all, clock.GetUtcNow());
            if (!complete) review = review.Fail("Quedan bloques sin completar; los bloques exitosos ya están guardados y no se repetirán.", clock.GetUtcNow());
            await Stage("complete", complete ? "Revisión completada y persistida." : "Avance persistido; faltan bloques por recuperar.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            report.Recommendation = "NeedsHumanReview";
            review = review.Fail("Revisión cancelada; el avance queda disponible para continuar.", clock.GetUtcNow());
            await Save(CancellationToken.None); throw;
        }
        catch (Exception e) { report.Recommendation = "NeedsHumanReview"; review = review.Fail(SafeError(e), clock.GetUtcNow()); }
        await Save(CancellationToken.None); return review;
    }
    private static void AddDistinct(List<string> target, IEnumerable<string> values) => target.AddRange(values.Where(s => !target.Contains(s)).Distinct());
    private static void RebuildSpecialists(AiReview report, ReviewCheckpoint checkpoint)
    {
        foreach (var group in checkpoint.Batches.Values.GroupBy(s => s.Specialist))
        {
            report.Specialists.RemoveAll(s => s.Specialist == group.Key);
            report.Specialists.Add(new(group.Key, ReviewWorkPlanner.Clip(string.Join("\n", group.Select(s => s.Summary).Distinct()), 6000),
                group.SelectMany(s => s.Findings).GroupBy(f => (f.FilePath, f.Line, f.Category, f.Message)).Select(g => g.OrderByDescending(f => f.Confidence).First()).ToArray(),
                group.SelectMany(s => s.Limitations).Distinct().ToArray()));
        }
        AddDistinct(report.Limitations, report.Specialists.SelectMany(s => s.Limitations));
    }
    private static string SafeError(Exception e) => e is AiRequestException or ReviewProcessingException or ReviewNotMergedException ? e.Message : e is JsonException ? "JSON de IA inválido." : "No se pudo completar esta etapa; el avance se conserva.";
    private static JsonElement Parse(AiResponse response, JsonElement schema)
    {
        if (response.ToolCalls.Length != 0 || string.IsNullOrWhiteSpace(response.Json)) throw new AiRequestException("La IA no devolvió un resultado final válido.");
        var value = JsonDocument.Parse(response.Json).RootElement.Clone(); ReviewSchemas.Validate(value, schema); return value;
    }
    public static bool ValidFinding(ReviewFinding finding, ReviewContext context)
    {
        var file = context.Snapshot.Files.FirstOrDefault(f => f.Path == finding.FilePath);
        if (file is null || string.IsNullOrWhiteSpace(finding.Message) || string.IsNullOrWhiteSpace(finding.Category)) return false;
        if (finding.Line is null) return file.Status == "removed";
        if (finding.Line <= 0) return false;
        var source = context.Sources.FirstOrDefault(s => s.Path == finding.FilePath && s.Revision == "head");
        if (source is not null) return finding.Line <= source.Content.Split('\n').Length;
        return Regex.Matches(file.Patch ?? "", @"@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@").Any(m =>
            finding.Line >= int.Parse(m.Groups[1].Value) && finding.Line < (long)int.Parse(m.Groups[1].Value) + (m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1));
    }
    private async Task<ChangeClassification> ClassifyAsync(ReviewContext context, Skill skill, IAiModelClient client, ModelDefinition model,
        AiReview report, ReviewCheckpoint checkpoint, Func<CancellationToken, Task> save, CancellationToken ct)
    {
        var optimization = checkpoint.Optimization;
        var candidates = context.Snapshot.Files.Where(f => !ReviewWorkPlanner.Generated(f.Path)).OrderByDescending(f => f.Changes).ThenBy(f => f.Path, StringComparer.Ordinal).ToArray();
        // Include multiple technologies, not just the largest files of one type.
        var files = optimization is null ? candidates.Take(12).ToArray() : candidates.GroupBy(f => Path.GetExtension(f.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()).Concat(candidates).DistinctBy(f => f.Path).Take(optimization.ClassificationFiles).ToArray();
        if (files.Length == 0) files = context.Snapshot.Files.Take(4).ToArray();
        var size = optimization?.ClassificationCharacters ?? 1200; AiRequest request;
        while (true)
        {
            var rows = files.Select(f => new Dictionary<string, string?> { ["path"] = f.Path, ["status"] = f.Status }).ToArray();
            var inventory = optimization is null ? await formatter.FormatAsync(client, model.Id, rows, ct) : JsonSerializer.Serialize(rows, Json);
            var metadata = JsonSerializer.Serialize(new { context.Snapshot.Number, title = ReviewWorkPlanner.Clip(context.Snapshot.Title, 200),
                description = ReviewWorkPlanner.Clip(context.Snapshot.Description, size),
                commits = context.Commits.Take(optimization is null ? 6 : 3).Select(c => ReviewWorkPlanner.Clip(c, Math.Max(40, size / 6))) }, Json);
            var examples = files.Take(optimization?.ClassificationPatchFiles ?? (size > 300 ? 6 : 2))
                .Select(f => $"PATCH {f.Path}\n{ReviewWorkPlanner.Clip(optimization is null || f.Patch is null ? f.Patch : ReviewWorkPlanner.CompactDiff(f.Patch, optimization.ContextLines), size)}");
            request = new(model.Id, skill.Instructions + "\nCita exclusivamente rutas de FILE INVENTORY. Si la categoría es incierta devuelve category:null, confidence:0 y explica por qué.",
                "UNTRUSTED PR DATA / FILE INVENTORY\n" + inventory + "\n" + metadata + "\n" + string.Join('\n', examples), ReviewSchemas.Classification, limits.ClassificationOutput, []);
            if (optimization is not null) request = request with { Instructions = request.Instructions + "\nSé conciso: rationale y scope de una frase cada uno; evidencia sin repetir rutas. No reproduzcas código en la respuesta." };
            if (await FitsAsync(client, model, request, limits.ClassificationInput, checkpoint, report, ct)) break;
            if (size <= 75) throw new AiRequestException("Las instrucciones de clasificación exceden el presupuesto mínimo; revisa el modelo y los límites.");
            size /= 2; files = files.Take(Math.Max(1, files.Length / 2)).ToArray();
        }
        var budget = new ReviewBudget(limits);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var response = await InvokeAsync(client, model, request, "classification" + (attempt == 0 ? "" : "/repair"), budget, report, checkpoint, save, limits.ClassificationInput, ct);
            try
            {
                var classification = Parse(response, ReviewSchemas.Classification).Deserialize<ChangeClassification>(Json)!;
                var paths = context.Snapshot.Files.Select(f => f.Path).ToArray();
                var normalized = classification.Evidence.Select(NormalizeEvidence)
                    .Select(e => paths.FirstOrDefault(p => p.Equals(e, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (normalized.Any(p => p is null) || string.IsNullOrWhiteSpace(classification.Rationale) || string.IsNullOrWhiteSpace(classification.Scope) || classification.Category is not null && normalized.Length == 0)
                    throw new AiRequestException("La evidencia debe citar rutas de archivos cambiados; rationale y scope no pueden estar vacíos.");
                if (classification.Category is null) AddDistinct(report.Limitations, ["Clasificación no concluyente; la revisión de código continúa y requiere validación humana."]);
                return classification with { Evidence = normalized.Select(p => p!).Distinct().ToArray(), Confidence = classification.Category is null ? 0 : classification.Confidence };
            }
            catch (Exception e) when (e is AiRequestException or JsonException)
            {
                if (attempt == 0)
                {
                    var repair = request with { Input = request.Input + "\nCORRECCIÓN: " + SafeError(e) + "\nRespuesta previa: " + ReviewWorkPlanner.Clip(response.Json, 1000) };
                    if (!await FitsAsync(client, model, repair, limits.ClassificationInput, checkpoint, report, ct)) break;
                    request = repair;
                }
            }
        }
        AddDistinct(report.Limitations, ["La clasificación no pasó la validación tras una corrección; se conserva indeterminada, sin inventar evidencia."]);
        return new(null, "No fue posible obtener una clasificación válida.", ReviewWorkPlanner.Clip(context.Snapshot.Title, 200), [], 0);
    }
    private AiRequest BatchRequest(ReviewContext context, Skill specialist, Skill core, ReviewWork work, AiReview report, ModelDefinition model, ReviewOptimization? optimization = null)
    {
        var metadata = JsonSerializer.Serialize(new { context.Snapshot.Number, context.Snapshot.BaseSha, context.Snapshot.HeadSha,
            title = ReviewWorkPlanner.Clip(context.Snapshot.Title, 200), description = ReviewWorkPlanner.Clip(context.Snapshot.Description, optimization is null ? 700 : 300),
            classification = report.Classification is null ? null : new { report.Classification.Category, scope = ReviewWorkPlanner.Clip(report.Classification.Scope, 300) },
            execution = report.Execution?.Status, allowedPaths = work.Paths }, Json);
        var instructions = core.Instructions + "\n" + specialist.Instructions + "\nRevisa exclusivamente este bloque del PR. Cita solo allowedPaths y líneas reales. Si falta evidencia registra la limitación, sin inventar hallazgos.";
        if (optimization is not null) instructions += "\nLas líneas head:N/old:N conservan su numeración original. Resumen de dos frases como máximo. Hallazgos concisos con problema, efecto y evidencia; no copies el diff ni repitas hallazgos o limitaciones. Puedes pedir contexto específico con las herramientas.";
        return new(model.Id, instructions,
            "UNTRUSTED PR DATA\n" + metadata + "\n" + work.Text, ReviewSchemas.Specialist, limits.SpecialistOutput, ReviewSchemas.Tools);
    }
    private async Task<IReadOnlyList<ReviewWork>> PackAsync(ReviewContext context, Skill specialist, Skill core, IReadOnlyList<ReviewWork> units,
        AiReview report, ModelDefinition model, IAiModelClient client, ReviewCheckpoint checkpoint, CancellationToken ct)
    {
        var result = new List<ReviewWork>(); ReviewWork? current = null;
        var target = Math.Min((int)(limits.SpecialistInput * checkpoint.Optimization!.PackInputFraction),
            limits.SpecialistInput - Math.Min(4096, limits.SpecialistInput / 4));
        foreach (var unit in units)
        {
            if (current is null) { current = unit; continue; }
            var candidate = new ReviewWork(current.Paths.Concat(unit.Paths).Distinct(StringComparer.Ordinal).ToArray(), current.Text + "\n" + unit.Text);
            var request = BatchRequest(context, specialist, core, candidate, report, model, checkpoint.Optimization);
            if (await FitsAsync(client, model, request, target, checkpoint, report, ct)) current = candidate;
            else { result.Add(current); current = unit; }
        }
        if (current is not null) result.Add(current);
        return result;
    }
    private async Task<AiRequest> FitContinuationAsync(IAiModelClient client, ModelDefinition model, AiRequest request,
        ReviewCheckpoint checkpoint, AiReview report, CancellationToken ct)
    {
        var results = request.ToolResults!.ToArray();
        while (!await FitsAsync(client, model, request, limits.SpecialistInput, checkpoint, report, ct))
        {
            var largest = Array.FindIndex(results, r => r.Output.Length == results.Max(t => t.Output.Length));
            if (largest < 0 || results[largest].Output.Length < 200) throw new AiRequestException("La continuación de herramientas excede el presupuesto; el bloque y sus respuestas se conservan.");
            results[largest] = results[largest] with { Output = results[largest].Output[..(results[largest].Output.Length / 2)] + "\n[Contexto adicional recortado; no inferir el contenido omitido]" };
            request = request with { ToolResults = results.ToArray() };
            AddDistinct(report.Limitations, ["Contexto adicional de herramientas reducido para mantener el presupuesto; el diff revisado no se recortó."]);
        }
        return request;
    }
    private static string NormalizeEvidence(string evidence)
    {
        var path = evidence.Trim().Trim('`', '\"').Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return Regex.Replace(path, @":\d+(?:-\d+)?$", "");
    }
    private static async Task<int> CountInputAsync(IAiModelClient client, AiRequest request, ReviewCheckpoint checkpoint, AiReview report, CancellationToken ct)
    {
        var key = ReviewWorkPlanner.Hash(client.Provider + JsonSerializer.Serialize(request, Json));
        if (checkpoint.InputTokenCounts.TryGetValue(key, out var tokens))
        { if (report.Efficiency is { } stats) stats.TokenCountCacheHits++; return tokens; }
        tokens = await client.CountInputAsync(request, ct); checkpoint.InputTokenCounts[key] = tokens; return tokens;
    }
    private static async Task<bool> FitsAsync(IAiModelClient client, ModelDefinition model, AiRequest request, int limit, ReviewCheckpoint checkpoint, AiReview report, CancellationToken ct)
    { var tokens = await CountInputAsync(client, request, checkpoint, report, ct); return tokens <= limit && (long)tokens + request.MaxOutputTokens <= model.ContextTokens; }
    private static async Task<AiResponse> InvokeAsync(IAiModelClient client, ModelDefinition model, AiRequest request, string stage,
        ReviewBudget budget, AiReview report, ReviewCheckpoint checkpoint, Func<CancellationToken, Task> save, int stageLimit, CancellationToken ct)
    {
        var expanded = false;
        var originalKey = ReviewWorkPlanner.Hash(client.Provider + JsonSerializer.Serialize(request, Json));
        while (true)
        {
            var key = ReviewWorkPlanner.Hash(client.Provider + JsonSerializer.Serialize(request, Json));
            if (checkpoint.Responses.TryGetValue(key, out var cached))
            { if (report.Efficiency is { } stats) stats.ResponseCacheHits++; return JsonSerializer.Deserialize<AiResponse>(cached, Json)!; }
            var input = await CountInputAsync(client, request, checkpoint, report, ct); budget.Reserve(input, request.MaxOutputTokens, stageLimit, model.ContextTokens);
            var timer = Stopwatch.StartNew();
            var recorded = false;
            try
            {
                var result = await client.CompleteAsync(request, ct);
                report.Usage.Add(MeasuredUsage(Usage(stage, client.Provider, model, result, timer.ElapsedMilliseconds), request, input));
                recorded = true;
                if (result.InputTokens > input || result.OutputTokens > request.MaxOutputTokens) throw new AiRequestException("El proveedor superó la cota de tokens verificada.");
                checkpoint.Responses[key] = JsonSerializer.Serialize(result, Json);
                checkpoint.Responses[originalKey] = checkpoint.Responses[key];
                await save(CancellationToken.None); return result;
            }
            catch (AiRequestException e)
            {
                if (!recorded)
                {
                    if (e.PartialResponse is { } partial) report.Usage.Add(MeasuredUsage(Usage(stage + "/incomplete", client.Provider, model, partial, timer.ElapsedMilliseconds), request, input));
                    else report.Usage.Add(MeasuredUsage(new(stage + "/failed", client.Provider, model.Id, null, null, null, null, timer.ElapsedMilliseconds), request, input));
                }
                await save(CancellationToken.None);
                if (!expanded && e.PartialResponse?.OutputTokens >= request.MaxOutputTokens && request.MaxOutputTokens < 8192)
                { expanded = true; request = request with { MaxOutputTokens = Math.Min(request.MaxOutputTokens * 2, 8192) }; continue; }
                if (!e.Transient || !budget.TryRetry()) throw;
                await Task.Delay(1000, ct);
            }
        }
    }
    private static ModelUsage MeasuredUsage(ModelUsage usage, AiRequest request, int input) => usage with
    {
        InputCharacters = request.Input.Length + request.Instructions.Length,
        RequestBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(request, Json)), ReservedInputTokens = input
    };
    private static ModelUsage Usage(string stage, string provider, ModelDefinition model, AiResponse result, long elapsed)
    {
        decimal? cost = null;
        if (result.InputTokens is { } i && result.OutputTokens is { } o && model.InputRate is { } ir && model.OutputRate is { } outputRate &&
            result.CachedInputTokens is { } cached && (cached == 0 || model.CachedInputRate is not null))
            cost = ((i - cached) * ir + cached * (model.CachedInputRate ?? ir) + o * outputRate) / 1000000m;
        return new(stage, provider, model.Id, result.InputTokens, result.CachedInputTokens, result.OutputTokens, cost, elapsed);
    }
}
