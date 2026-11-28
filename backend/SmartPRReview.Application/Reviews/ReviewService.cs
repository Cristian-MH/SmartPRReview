using SmartPRReview.Application.Abstractions;
using SmartPRReview.Application.AI;
using SmartPRReview.Domain.Reviews;
using System.Collections.Concurrent;

namespace SmartPRReview.Application.Reviews;

public sealed class ReviewService(IReviewStore store, IAiRegistry registry, ReviewPipeline pipeline, TimeProvider timeProvider, AiRequestCredentials credentials, IGitHubPullRequestClient github)
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, bool> eligible = new(StringComparer.Ordinal);
    public async Task EnsureEligibleAsync(RepositoryReference repository, string? token, CancellationToken ct)
    {
        if (repository.Provider != RepositoryProvider.GitHub || repository.PullRequestNumber is not > 0) throw new ArgumentException("Se requiere un PR válido de GitHub.");
        var key = ReviewReuse.RepositoryKey(repository.Location) + "#" + repository.PullRequestNumber;
        if (eligible.ContainsKey(key)) return;
        if (!await store.IsKnownMergedAsync(repository, ct))
        {
            var metadata = await github.GetRevisionAsync(repository.Location, repository.PullRequestNumber.Value, ct, token);
            if (!metadata.IsMerged) throw new ReviewNotMergedException();
        }
        eligible[key] = true;
    }
    public ResolvedAi Validate(AiSelection? selection, string? apiKey = null)
    {
        credentials.Set(apiKey);
        return registry.Resolve(selection);
    }
    public async Task<Review> CreateAsync(CreateReviewCommand command, CancellationToken cancellationToken, ProgressSink? progress = null)
    {
        var key = $"{ReviewReuse.RepositoryKey(command.Repository.Location)}#{command.Repository.PullRequestNumber}";
        var gate = Gates[(StringComparer.Ordinal.GetHashCode(key) & int.MaxValue) % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try { return await CreateCoreAsync(command, cancellationToken, progress); }
        finally { gate.Release(); }
    }
    private async Task<Review> CreateCoreAsync(CreateReviewCommand command, CancellationToken cancellationToken, ProgressSink? progress)
    {
        await EnsureEligibleAsync(command.Repository, command.GitHubToken, cancellationToken);
        var cached = await store.FindCompletedAsync(command.Repository, command.Ai ?? new(), cancellationToken);
        if (cached is not null)
        {
            if (cached.PullRequest is { IsMerged: false } beforeMerge)
            {
                cached = cached with { PullRequest = beforeMerge with { IsMerged = true, State = "closed" } };
                await store.SetAsync(cached, cancellationToken);
            }
            if (progress is not null) await progress(new("started", cached.Id, "reused", "El PR ya está completado; se omite el análisis."), cancellationToken);
            return cached;
        }
        var selection = Validate(command.Ai, command.AiApiKey);
        var previous = await store.FindLatestAsync(command.Repository, cancellationToken);
        if (previous is not null && progress is not null)
            await progress(new("started", previous.Id, "resuming", "Retomando las etapas pendientes del PR guardado."), cancellationToken);
        if (previous?.Checkpoint is { DefinitionHash.Length: > 0 } && previous.PullRequest is { } pinned && command.Repository.PullRequestNumber is { } number)
        {
            PullRequestRevision current;
            try { current = await github.GetRevisionAsync(command.Repository.Location, number, cancellationToken, command.GitHubToken); }
            catch (Exception error) when (error is ReviewProcessingException or HttpRequestException)
            {
                var failed = previous.Fail(error is ReviewProcessingException ? error.Message : "No se pudo verificar el PR en GitHub; el avance permanece guardado.", timeProvider.GetUtcNow());
                await store.SetAsync(failed, CancellationToken.None);
                return failed;
            }
            if (pinned.BaseSha != current.BaseSha || pinned.HeadSha != current.HeadSha)
                previous = previous with { Ai = null, Checkpoint = null, PullRequest = null, Findings = [] };
        }
        var review = previous is null ? Review.Create(Guid.NewGuid(), command.Repository, timeProvider.GetUtcNow()) :
            previous with { Status = ReviewStatus.Processing, Error = null, UpdatedAt = timeProvider.GetUtcNow() };
        await store.SetAsync(review, cancellationToken);
        if (progress is not null) await progress(new("started", review.Id, "starting", "Iniciando revisión."), cancellationToken);
        return await pipeline.RunAsync(review, selection, command.GitHubToken, progress, cancellationToken);
    }
    public Task<Review?> GetAsync(Guid id, CancellationToken cancellationToken) => store.GetAsync(id, cancellationToken);
}
